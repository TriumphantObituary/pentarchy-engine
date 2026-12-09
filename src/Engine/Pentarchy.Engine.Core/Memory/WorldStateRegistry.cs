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
    private readonly byte* _slabPtr;
    private readonly nuint _slabByteLength;
    private readonly int _pageCount;
    private readonly MemoryPage[] _pages;
    private readonly ulong[] _dirtyPageMask;
    private readonly uint[] _freePageStack;
    private readonly object _poolLock = new();

    private int _freePageTop;
    private bool _disposed;

    public int Capacity => _pageCount;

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
        _slabByteLength = (nuint)pageCount * MemoryPage.PageSize;
        _slabPtr = (byte*)NativeMemory.AllocZeroed(_slabByteLength);

        try
        {
            _pages = new MemoryPage[pageCount];
            _dirtyPageMask = new ulong[(pageCount + 63) / 64];
            _freePageStack = new uint[pageCount];
            _freePageTop = pageCount;

            for (int i = 0; i < pageCount; i++)
            {
                byte* pagePtr = _slabPtr + ((nuint)i * MemoryPage.PageSize);
                _pages[i] = new MemoryPage(pagePtr, pageId: (uint)i, entityId: 0, pageTypeMode: 0);
                _freePageStack[pageCount - 1 - i] = (uint)i;
            }
        }
        catch
        {
            NativeMemory.Free(_slabPtr);
            _slabPtr = null;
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
        ThrowIfDisposed();

        uint pageId;
        MemoryPage page;

        lock (_poolLock)
        {
            if (_freePageTop == 0)
            {
                throw new InvalidOperationException("WorldStateRegistry capacity exhausted. No free pages available.");
            }

            pageId = _freePageStack[--_freePageTop];
            page = _pages[pageId];
            page.AdvancePageGenerationOnRecycle();
            page.EntityId = entityId;
            page.PageTypeMode = pageTypeMode;
        }

        MarkDirty(pageId);
        return pageId;
    }

    public void ReleaseSlot(uint pageId, int slotIndex)
    {
        ThrowIfDisposed();
        ValidatePageBounds(pageId);

        MemoryPage page = _pages[pageId];
        bool recycled = false;

        lock (_poolLock)
        {
            page.FreeSlot(slotIndex);

            if (page.IsEmpty)
            {
                page.EntityId = 0;
                page.PageTypeMode = 0;
                _freePageStack[_freePageTop++] = pageId;
                recycled = true;
            }
        }

        MarkDirty(pageId);
        _ = recycled;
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
        ThrowIfDisposed();
        ValidateRoute(pageId, expectedMode: 0);

        Span<byte> scratchpad = stackalloc byte[MemoryPage.SlotSize];
        attribute.Serialize(scratchpad);
        _pages[pageId].AllocateSlot(slotIndex, scratchpad);
        MarkDirty(pageId);
    }

    public bool TryCommitAttribute(
        uint pageId,
        int slotIndex,
        ushort expectedPageGeneration,
        byte expectedSlotGeneration,
        AttributeTuple attribute)
    {
        ThrowIfDisposed();
        ValidateRoute(pageId, expectedMode: 0);

        MemoryPage page = _pages[pageId];
        if (page.PageGeneration != expectedPageGeneration || page.GetSlotGeneration(slotIndex) != expectedSlotGeneration)
        {
            return false;
        }

        Span<byte> scratchpad = stackalloc byte[MemoryPage.SlotSize];
        attribute.Serialize(scratchpad);
        page.AllocateSlot(slotIndex, scratchpad);
        MarkDirty(pageId);
        return true;
    }

    public AttributeTuple FetchAttribute(uint pageId, int slotIndex)
    {
        ThrowIfDisposed();
        ValidateFetch(pageId, slotIndex, expectedMode: 0);
        return AttributeTuple.Deserialize(_pages[pageId].GetSlotReadOnlySpan(slotIndex));
    }

    public bool TryFetchAttribute(uint pageId, int slotIndex, out AttributeTuple attribute)
    {
        attribute = default;
        if (_disposed || pageId >= (uint)_pageCount || slotIndex < 0 || slotIndex >= MemoryPage.MaxSlots)
        {
            return false;
        }

        MemoryPage page = _pages[pageId];
        if (page.PageTypeMode != 0 || !page.IsSlotActive(slotIndex))
        {
            return false;
        }

        attribute = AttributeTuple.Deserialize(page.GetSlotReadOnlySpan(slotIndex));
        return true;
    }

    public void CommitTag(uint pageId, int slotIndex, MetadataTag tag)
    {
        ThrowIfDisposed();
        ValidateRoute(pageId, expectedMode: 1);

        Span<byte> scratchpad = stackalloc byte[MemoryPage.SlotSize];
        tag.Serialize(scratchpad);
        _pages[pageId].AllocateSlot(slotIndex, scratchpad);
        MarkDirty(pageId);
    }

    public bool TryCommitTag(
        uint pageId,
        int slotIndex,
        ushort expectedPageGeneration,
        byte expectedSlotGeneration,
        MetadataTag tag)
    {
        ThrowIfDisposed();
        ValidateRoute(pageId, expectedMode: 1);

        MemoryPage page = _pages[pageId];
        if (page.PageGeneration != expectedPageGeneration || page.GetSlotGeneration(slotIndex) != expectedSlotGeneration)
        {
            return false;
        }

        Span<byte> scratchpad = stackalloc byte[MemoryPage.SlotSize];
        tag.Serialize(scratchpad);
        page.AllocateSlot(slotIndex, scratchpad);
        MarkDirty(pageId);
        return true;
    }

    public MetadataTag FetchTag(uint pageId, int slotIndex)
    {
        ThrowIfDisposed();
        ValidateFetch(pageId, slotIndex, expectedMode: 1);
        return MetadataTag.Deserialize(_pages[pageId].GetSlotReadOnlySpan(slotIndex));
    }

    public bool TryFetchTag(uint pageId, int slotIndex, out MetadataTag tag)
    {
        tag = default;
        if (_disposed || pageId >= (uint)_pageCount || slotIndex < 0 || slotIndex >= MemoryPage.MaxSlots)
        {
            return false;
        }

        MemoryPage page = _pages[pageId];
        if (page.PageTypeMode != 1 || !page.IsSlotActive(slotIndex))
        {
            return false;
        }

        tag = MetadataTag.Deserialize(page.GetSlotReadOnlySpan(slotIndex));
        return true;
    }

    public void CommitEdge(uint pageId, int slotIndex, GraphEdge edge)
    {
        ThrowIfDisposed();
        ValidateRoute(pageId, expectedMode: 2);

        Span<byte> scratchpad = stackalloc byte[MemoryPage.SlotSize];
        edge.Serialize(scratchpad);
        _pages[pageId].AllocateSlot(slotIndex, scratchpad);
        MarkDirty(pageId);
    }

    public bool TryCommitEdge(
        uint pageId,
        int slotIndex,
        ushort expectedPageGeneration,
        byte expectedSlotGeneration,
        GraphEdge edge)
    {
        ThrowIfDisposed();
        ValidateRoute(pageId, expectedMode: 2);

        MemoryPage page = _pages[pageId];
        if (page.PageGeneration != expectedPageGeneration || page.GetSlotGeneration(slotIndex) != expectedSlotGeneration)
        {
            return false;
        }

        Span<byte> scratchpad = stackalloc byte[MemoryPage.SlotSize];
        edge.Serialize(scratchpad);
        page.AllocateSlot(slotIndex, scratchpad);
        MarkDirty(pageId);
        return true;
    }

    public GraphEdge FetchEdge(uint pageId, int slotIndex)
    {
        ThrowIfDisposed();
        ValidateFetch(pageId, slotIndex, expectedMode: 2);
        return GraphEdge.Deserialize(_pages[pageId].GetSlotReadOnlySpan(slotIndex));
    }

    public bool TryFetchEdge(uint pageId, int slotIndex, out GraphEdge edge)
    {
        edge = default;
        if (_disposed || pageId >= (uint)_pageCount || slotIndex < 0 || slotIndex >= MemoryPage.MaxSlots)
        {
            return false;
        }

        MemoryPage page = _pages[pageId];
        if (page.PageTypeMode != 2 || !page.IsSlotActive(slotIndex))
        {
            return false;
        }

        edge = GraphEdge.Deserialize(page.GetSlotReadOnlySpan(slotIndex));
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
        if (_slabPtr != null)
        {
            NativeMemory.Free(_slabPtr);
        }
    }
}