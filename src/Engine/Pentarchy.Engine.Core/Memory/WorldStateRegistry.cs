using System;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using Pentarchy.Engine.Core.Primitives;

namespace Pentarchy.Engine.Core.Memory;

/// <summary>
/// The master flat coordination matrix backed by a single contiguous unmanaged memory slab.
/// Directs, maps, and safeguards raw binary pages across isolated typologies and concurrent workers.
/// </summary>
public sealed unsafe class WorldStateRegistry : IDisposable
{
    private readonly AlignedNativeSlab _slab;
    private readonly int _pageCount;
    private readonly MemoryPage[] _pages;
    private readonly ulong[] _dirtyPageMask;
    private readonly uint[] _freePageStack;
    private readonly bool[] _isPageFree;
    private readonly object _poolLock = new();

    private int _freePageTop;
    private bool _disposed;

    public int Capacity => _pageCount;

    public bool IsCacheLineAligned => !_disposed && _slab.IsAligned64;

    public int DirtyPageCount
    {
        get
        {
            ThrowIfDisposed();
            int count = 0;
            for (int i = 0; i < _dirtyPageMask.Length; i++)
            {
                count += BitOperations.PopCount(Volatile.Read(ref _dirtyPageMask[i]));
            }
            return count;
        }
    }

    public int AvailablePages
    {
        get
        {
            ThrowIfDisposed();
            lock (_poolLock)
            {
                return _freePageTop;
            }
        }
    }

    public WorldStateRegistry(int pageCount)
    {
        if (pageCount <= 0)
        {
            throw new ArgumentException("Registry must contain at least one memory page.", nameof(pageCount));
        }

        _pageCount = pageCount;
        nuint slabByteLength = checked((nuint)pageCount * MemoryPage.PageSize);
        _slab = new AlignedNativeSlab(slabByteLength, MemoryPage.CacheLineSize);

        try
        {
            byte* slabPtr = _slab.Pointer;
            _pages = new MemoryPage[pageCount];
            _dirtyPageMask = new ulong[(pageCount + 63) / 64];
            _freePageStack = new uint[pageCount];
            _isPageFree = new bool[pageCount];
            _freePageTop = pageCount;

            for (int i = 0; i < pageCount; i++)
            {
                byte* pagePtr = slabPtr + ((nuint)i * MemoryPage.PageSize);
                _pages[i] = new MemoryPage(pagePtr, pageId: (uint)i, entityId: 0, pageTypeMode: 0);
                _freePageStack[pageCount - 1 - i] = (uint)i;
                _isPageFree[i] = true;
            }
        }
        catch
        {
            _slab.Dispose();
            throw;
        }
    }

    // =========================================================================
    // PAGE LIFECYCLE & RECYCLING MANAGEMENT
    // =========================================================================

    public MemoryPage GetPage(uint pageId)
    {
        ThrowIfDisposed();
        ValidatePageBounds(pageId);
        return _pages[pageId];
    }

    public uint RentPage(ulong entityId, byte pageTypeMode)
    {
        if (!TryRentPage(entityId, pageTypeMode, out uint pageId))
        {
            throw new InvalidOperationException("WorldStateRegistry capacity exhausted. No free pages available.");
        }

        return pageId;
    }

    /// <summary>
    /// Attempts to rent a free page without throwing when registry capacity is exhausted.
    /// </summary>
    public bool TryRentPage(ulong entityId, byte pageTypeMode, out uint pageId)
    {
        ThrowIfDisposed();

        lock (_poolLock)
        {
            if (_freePageTop == 0)
            {
                pageId = 0;
                return false;
            }

            pageId = _freePageStack[--_freePageTop];
            _isPageFree[pageId] = false;
            MemoryPage page = _pages[pageId];
            page.AdvancePageGenerationOnRecycle();
            page.EntityId = entityId;
            page.PageTypeMode = pageTypeMode;
        }

        MarkDirty(pageId);
        return true;
    }

    public void ReleaseSlot(uint pageId, int slotIndex)
    {
        ThrowIfDisposed();
        ValidatePageBounds(pageId);

        MemoryPage page = _pages[pageId];

        lock (_poolLock)
        {
            page.FreeSlot(slotIndex);

            if (page.IsEmpty && !_isPageFree[pageId])
            {
                page.EntityId = 0;
                page.PageTypeMode = 0;
                _isPageFree[pageId] = true;
                _freePageStack[_freePageTop++] = pageId;
            }
        }

        MarkDirty(pageId);
    }

    /// <summary>
    /// Clears all active slots on a page and returns it to the free pool if not already free.
    /// </summary>
    public bool RecyclePage(uint pageId)
    {
        ThrowIfDisposed();
        ValidatePageBounds(pageId);

        lock (_poolLock)
        {
            if (_isPageFree[pageId])
            {
                return false;
            }

            MemoryPage page = _pages[pageId];
            page.ClearAllSlots();
            page.EntityId = 0;
            page.PageTypeMode = 0;
            _isPageFree[pageId] = true;
            _freePageStack[_freePageTop++] = pageId;
        }

        MarkDirty(pageId);
        return true;
    }

    public ulong GetEntityOwnerOfPage(uint pageId)
    {
        ThrowIfDisposed();
        ValidatePageBounds(pageId);
        return _pages[pageId].EntityId;
    }

    public void AssignPageToEntity(uint pageId, ulong entityId, byte pageTypeMode)
    {
        ThrowIfDisposed();
        ValidatePageBounds(pageId);

        lock (_poolLock)
        {
            _pages[pageId].EntityId = entityId;
            _pages[pageId].PageTypeMode = pageTypeMode;
        }

        MarkDirty(pageId);
    }

    // =========================================================================
    // DOUBLE-BUFFER SYNCHRONIZATION
    // =========================================================================

    public void MarkDirty(uint pageId)
    {
        ThrowIfDisposed();
        ValidatePageBounds(pageId);

        int wordIndex = (int)(pageId >> 6);
        int bitIndex = (int)(pageId & 63);
        Interlocked.Or(ref _dirtyPageMask[wordIndex], 1UL << bitIndex);
    }

    public void SyncDirtyPagesFrom(WorldStateRegistry source)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(source);
        source.ThrowIfDisposed();

        if (source._pageCount != _pageCount)
        {
            throw new ArgumentException("Cannot synchronize registries of mismatched capacities.", nameof(source));
        }

        for (int wordIdx = 0; wordIdx < _dirtyPageMask.Length; wordIdx++)
        {
            ulong dirtyWord = Interlocked.Exchange(ref source._dirtyPageMask[wordIdx], 0UL);
            if (dirtyWord == 0)
            {
                continue;
            }

            int basePageIndex = wordIdx << 6;
            while (dirtyWord != 0)
            {
                int bitOffset = BitOperations.TrailingZeroCount(dirtyWord);
                int pageIndex = basePageIndex + bitOffset;

                if (pageIndex < _pageCount)
                {
                    _pages[pageIndex].CopyFrom(source._pages[pageIndex]);
                }

                dirtyWord &= dirtyWord - 1;
            }
        }
    }

    // =========================================================================
    // UNIVERSAL ZERO-ALLOCATION PRIMITIVE MATRIX
    // =========================================================================

    public void CommitAttribute(uint pageId, int slotIndex, AttributeTuple attribute)
    {
        Span<byte> scratchpad = stackalloc byte[MemoryPage.SlotSize];
        attribute.Serialize(scratchpad);
        CommitSlot(pageId, slotIndex, expectedMode: 0, scratchpad);
    }

    public bool TryCommitAttribute(
        uint pageId,
        int slotIndex,
        ushort expectedPageGeneration,
        byte expectedSlotGeneration,
        AttributeTuple attribute)
    {
        Span<byte> scratchpad = stackalloc byte[MemoryPage.SlotSize];
        attribute.Serialize(scratchpad);
        return TryCommitSlot(pageId, slotIndex, expectedMode: 0, expectedPageGeneration, expectedSlotGeneration, scratchpad);
    }

    public AttributeTuple FetchAttribute(uint pageId, int slotIndex)
    {
        return AttributeTuple.Deserialize(FetchSlotSpan(pageId, slotIndex, expectedMode: 0));
    }

    public bool TryFetchAttribute(uint pageId, int slotIndex, out AttributeTuple attribute)
    {
        if (!TryFetchSlotSpan(pageId, slotIndex, expectedMode: 0, out ReadOnlySpan<byte> slotSpan))
        {
            attribute = default;
            return false;
        }

        attribute = AttributeTuple.Deserialize(slotSpan);
        return true;
    }

    public void CommitTag(uint pageId, int slotIndex, MetadataTag tag)
    {
        Span<byte> scratchpad = stackalloc byte[MemoryPage.SlotSize];
        tag.Serialize(scratchpad);
        CommitSlot(pageId, slotIndex, expectedMode: 1, scratchpad);
    }

    public bool TryCommitTag(
        uint pageId,
        int slotIndex,
        ushort expectedPageGeneration,
        byte expectedSlotGeneration,
        MetadataTag tag)
    {
        Span<byte> scratchpad = stackalloc byte[MemoryPage.SlotSize];
        tag.Serialize(scratchpad);
        return TryCommitSlot(pageId, slotIndex, expectedMode: 1, expectedPageGeneration, expectedSlotGeneration, scratchpad);
    }

    public MetadataTag FetchTag(uint pageId, int slotIndex)
    {
        return MetadataTag.Deserialize(FetchSlotSpan(pageId, slotIndex, expectedMode: 1));
    }

    public bool TryFetchTag(uint pageId, int slotIndex, out MetadataTag tag)
    {
        if (!TryFetchSlotSpan(pageId, slotIndex, expectedMode: 1, out ReadOnlySpan<byte> slotSpan))
        {
            tag = default;
            return false;
        }

        tag = MetadataTag.Deserialize(slotSpan);
        return true;
    }

    public void CommitEdge(uint pageId, int slotIndex, GraphEdge edge)
    {
        Span<byte> scratchpad = stackalloc byte[MemoryPage.SlotSize];
        edge.Serialize(scratchpad);
        CommitSlot(pageId, slotIndex, expectedMode: 2, scratchpad);
    }

    public bool TryCommitEdge(
        uint pageId,
        int slotIndex,
        ushort expectedPageGeneration,
        byte expectedSlotGeneration,
        GraphEdge edge)
    {
        Span<byte> scratchpad = stackalloc byte[MemoryPage.SlotSize];
        edge.Serialize(scratchpad);
        return TryCommitSlot(pageId, slotIndex, expectedMode: 2, expectedPageGeneration, expectedSlotGeneration, scratchpad);
    }

    public GraphEdge FetchEdge(uint pageId, int slotIndex)
    {
        return GraphEdge.Deserialize(FetchSlotSpan(pageId, slotIndex, expectedMode: 2));
    }

    public bool TryFetchEdge(uint pageId, int slotIndex, out GraphEdge edge)
    {
        if (!TryFetchSlotSpan(pageId, slotIndex, expectedMode: 2, out ReadOnlySpan<byte> slotSpan))
        {
            edge = default;
            return false;
        }

        edge = GraphEdge.Deserialize(slotSpan);
        return true;
    }

    private void CommitSlot(uint pageId, int slotIndex, byte expectedMode, ReadOnlySpan<byte> payload)
    {
        ThrowIfDisposed();
        ValidateRoute(pageId, expectedMode);

        _pages[pageId].AllocateSlot(slotIndex, payload);
        MarkDirty(pageId);
    }

    private bool TryCommitSlot(
        uint pageId,
        int slotIndex,
        byte expectedMode,
        ushort expectedPageGeneration,
        byte expectedSlotGeneration,
        ReadOnlySpan<byte> payload)
    {
        ThrowIfDisposed();
        ValidateRoute(pageId, expectedMode);

        lock (_poolLock)
        {
            MemoryPage page = _pages[pageId];
            if (page.PageGeneration != expectedPageGeneration || page.GetSlotGeneration(slotIndex) != expectedSlotGeneration)
            {
                return false;
            }

            page.AllocateSlot(slotIndex, payload);
        }

        MarkDirty(pageId);
        return true;
    }

    private ReadOnlySpan<byte> FetchSlotSpan(uint pageId, int slotIndex, byte expectedMode)
    {
        ThrowIfDisposed();
        ValidateFetch(pageId, slotIndex, expectedMode);
        return _pages[pageId].GetSlotReadOnlySpan(slotIndex);
    }

    private bool TryFetchSlotSpan(uint pageId, int slotIndex, byte expectedMode, out ReadOnlySpan<byte> slotSpan)
    {
        if (_disposed || pageId >= (uint)_pageCount || slotIndex < 0 || slotIndex >= MemoryPage.MaxSlots)
        {
            slotSpan = default;
            return false;
        }

        MemoryPage page = _pages[pageId];
        if (page.PageTypeMode != expectedMode || !page.IsSlotActive(slotIndex))
        {
            slotSpan = default;
            return false;
        }

        slotSpan = page.GetSlotReadOnlySpan(slotIndex);
        return true;
    }

    // =========================================================================
    // ARCHITECTURAL PROTECTION SHUTTERS & LIFECYCLE
    // =========================================================================

    private void ValidateRoute(uint pageId, byte expectedMode)
    {
        ValidatePageBounds(pageId);
        MemoryPage page = _pages[pageId];

        if (page.PageTypeMode != expectedMode)
        {
            throw new InvalidOperationException(
                $"Typology Mismatch! Cannot map mode {expectedMode} primitives into a page allocated for mode {page.PageTypeMode}.");
        }
    }

    private void ValidateFetch(uint pageId, int slotIndex, byte expectedMode)
    {
        ValidateRoute(pageId, expectedMode);

        if (!_pages[pageId].IsSlotActive(slotIndex))
        {
            throw new InvalidOperationException(
                $"Read Violation! Attempted to access unallocated slot track index {slotIndex} on Page {pageId}.");
        }
    }

    private void ValidatePageBounds(uint pageId)
    {
        if (pageId >= (uint)_pageCount)
        {
            throw new ArgumentOutOfRangeException(
                nameof(pageId), $"Page ID {pageId} falls outside configured registry boundaries (0..{_pageCount - 1}).");
        }
    }

    internal void RebuildFreePoolFromPages()
    {
        ThrowIfDisposed();

        lock (_poolLock)
        {
            _freePageTop = 0;
            for (int i = _pageCount - 1; i >= 0; i--)
            {
                MemoryPage page = _pages[i];
                bool isFree = page.IsEmpty && page.EntityId == 0;
                _isPageFree[i] = isFree;
                if (isFree)
                {
                    _freePageStack[_freePageTop++] = (uint)i;
                }
            }
        }
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _slab.Dispose();
    }
}