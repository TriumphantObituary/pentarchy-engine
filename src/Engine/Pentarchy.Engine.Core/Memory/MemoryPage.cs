using System;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;

namespace Pentarchy.Engine.Core.Memory;

/// <summary>
/// A fixed-size, contiguous 1KB block of raw unmanaged memory representing a sector of world state.
/// Acts as the physical, allocation-free substrate for Level 3/4 systems.
/// </summary>
public sealed unsafe class MemoryPage : IDisposable
{
    public const int PageSize = 1024;
    public const int CacheLineSize = 64;
    public const int HeaderSize = 64;
    public const int SlotSize = 32;
    public const int MaxSlots = (PageSize - HeaderSize) / SlotSize; // 30 contiguous slots
    public const uint ValidSlotMask = (1U << MaxSlots) - 1;

    private const int GenerationTableOffset = 20;   // Bytes 20..49: 30 x 1-byte slot ABA counters
    private const int PageGenerationOffset = 50;  // Bytes 50..51: ushort page recycle epoch

    private readonly AlignedNativeSlab? _ownedSlab;
    private readonly byte* _ptr;
    private bool _disposed;

    public bool IsCacheLineAligned => !_disposed && _ptr != null && ((nuint)_ptr & ((nuint)CacheLineSize - 1)) == 0;

    public Span<byte> BufferSpan
    {
        get
        {
            ThrowIfDisposed();
            return new Span<byte>(_ptr, PageSize);
        }
    }

    public ReadOnlySpan<byte> ReadOnlyBufferSpan
    {
        get
        {
            ThrowIfDisposed();
            return new ReadOnlySpan<byte>(_ptr, PageSize);
        }
    }

    internal byte* RawPointer
    {
        get
        {
            ThrowIfDisposed();
            return _ptr;
        }
    }

    // Bytes 00..03: 32-bit physical registry index
    public uint PageId
    {
        get => BinaryPrimitives.ReadUInt32LittleEndian(ReadOnlyBufferSpan.Slice(0, 4));
        set => BinaryPrimitives.WriteUInt32LittleEndian(BufferSpan.Slice(0, 4), value);
    }

    // Bytes 04..11: Full 64-bit logical entity handle
    public ulong EntityId
    {
        get => BinaryPrimitives.ReadUInt64LittleEndian(ReadOnlyBufferSpan.Slice(4, 8));
        set => BinaryPrimitives.WriteUInt64LittleEndian(BufferSpan.Slice(4, 8), value);
    }

    // Bytes 12..15: Dense 30-bit active slot bitmask (1 = active, 0 = free)
    public uint AllocationMask
    {
        get => BinaryPrimitives.ReadUInt32LittleEndian(ReadOnlyBufferSpan.Slice(12, 4));
        private set => BinaryPrimitives.WriteUInt32LittleEndian(BufferSpan.Slice(12, 4), value);
    }

    // Byte 16: Structural Typology Mode (0 = Attribute, 1 = Metadata, 2 = Graph)
    public byte PageTypeMode
    {
        get => ReadOnlyBufferSpan[16];
        set => BufferSpan[16] = value;
    }

    // Bytes 17..19: Reserved alignment padding

    // Bytes 50..51: 16-bit page generation counter (non-zero active epoch on recycle)
    public ushort PageGeneration
    {
        get => BinaryPrimitives.ReadUInt16LittleEndian(ReadOnlyBufferSpan.Slice(PageGenerationOffset, 2));
        internal set => BinaryPrimitives.WriteUInt16LittleEndian(BufferSpan.Slice(PageGenerationOffset, 2), value);
    }

    public bool IsEmpty => AllocationMask == 0;

    public MemoryPage(uint pageId, ulong entityId, byte pageTypeMode = 0)
    {
        _ownedSlab = new AlignedNativeSlab(PageSize, CacheLineSize);
        _ptr = _ownedSlab.Pointer;
        PageId = pageId;
        EntityId = entityId;
        PageTypeMode = pageTypeMode;
        PageGeneration = 1;
    }

    internal MemoryPage(byte* externalPagePtr, uint pageId, ulong entityId, byte pageTypeMode = 0)
    {
        if (externalPagePtr == null)
        {
            throw new ArgumentNullException(nameof(externalPagePtr));
        }

        _ownedSlab = null;
        _ptr = externalPagePtr;
        PageId = pageId;
        EntityId = entityId;
        PageTypeMode = pageTypeMode;
        if (PageGeneration == 0)
        {
            PageGeneration = 1;
        }
    }

    public byte GetSlotGeneration(int slotIndex)
    {
        ValidateSlotIndex(slotIndex);
        return ReadOnlyBufferSpan[GenerationTableOffset + slotIndex];
    }

    public void AllocateSlot(int slotIndex, ReadOnlySpan<byte> data)
    {
        ValidateSlotIndex(slotIndex);
        if (data.Length != SlotSize)
        {
            throw new ArgumentException($"Slot payload must be exactly {SlotSize} bytes.", nameof(data));
        }

        int targetOffset = HeaderSize + (slotIndex * SlotSize);
        Span<byte> span = BufferSpan;
        data.CopyTo(span.Slice(targetOffset, SlotSize));

        AllocationMask |= (1U << slotIndex);
    }

    public void FreeSlot(int slotIndex)
    {
        ValidateSlotIndex(slotIndex);

        if (IsSlotActive(slotIndex))
        {
            AllocationMask &= ~(1U << slotIndex);

            int targetOffset = HeaderSize + (slotIndex * SlotSize);
            BufferSpan.Slice(targetOffset, SlotSize).Clear();

            Span<byte> span = BufferSpan;
            span[GenerationTableOffset + slotIndex]++;
        }
    }

    /// <summary>
    /// Finds the lowest-indexed vacant slot in O(1) using hardware bit-scan.
    /// </summary>
    public bool TryFindFreeSlot(out int slotIndex)
    {
        uint freeMask = (~AllocationMask) & ValidSlotMask;
        if (freeMask == 0)
        {
            slotIndex = -1;
            return false;
        }

        slotIndex = BitOperations.TrailingZeroCount(freeMask);
        return true;
    }

    /// <summary>
    /// Clears all active slots on this page, zeroing payloads and bumping their slot generations.
    /// </summary>
    public void ClearAllSlots()
    {
        uint active = AllocationMask & ValidSlotMask;
        if (active == 0)
        {
            return;
        }

        Span<byte> span = BufferSpan;
        while (active != 0)
        {
            int slotIndex = BitOperations.TrailingZeroCount(active);
            int targetOffset = HeaderSize + (slotIndex * SlotSize);
            span.Slice(targetOffset, SlotSize).Clear();
            span[GenerationTableOffset + slotIndex]++;
            active &= active - 1;
        }

        AllocationMask = 0;
    }

    internal void AdvancePageGenerationOnRecycle()
    {
        ushort next = (ushort)(PageGeneration + 1);
        PageGeneration = next == 0 ? (ushort)1 : next;
    }

    public bool IsSlotActive(int slotIndex)
    {
        ValidateSlotIndex(slotIndex);
        return (AllocationMask & (1U << slotIndex)) != 0;
    }

    public Span<byte> GetSlotMutableSpan(int slotIndex)
    {
        ValidateSlotIndex(slotIndex);
        int targetOffset = HeaderSize + (slotIndex * SlotSize);
        return BufferSpan.Slice(targetOffset, SlotSize);
    }

    public ReadOnlySpan<byte> GetSlotReadOnlySpan(int slotIndex)
    {
        ValidateSlotIndex(slotIndex);
        int targetOffset = HeaderSize + (slotIndex * SlotSize);
        return ReadOnlyBufferSpan.Slice(targetOffset, SlotSize);
    }

    public void CopyFrom(MemoryPage source)
    {
        ArgumentNullException.ThrowIfNull(source);
        source.ReadOnlyBufferSpan.CopyTo(BufferSpan);
    }

    public void Write(int offset, ReadOnlySpan<byte> data)
    {
        if (offset < HeaderSize || offset + data.Length > PageSize)
        {
            throw new ArgumentOutOfRangeException(nameof(offset), "Write operation violates physical page space guardrails.");
        }

        data.CopyTo(BufferSpan.Slice(offset, data.Length));
    }

    public ReadOnlySpan<byte> Read(int offset, int length)
    {
        if (offset < HeaderSize || offset + length > PageSize)
        {
            throw new ArgumentOutOfRangeException(nameof(offset), "Read operation violates physical page space guardrails.");
        }

        return ReadOnlyBufferSpan.Slice(offset, length);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _ownedSlab?.Dispose();
    }

    private void ValidateSlotIndex(int slotIndex)
    {
        if (slotIndex < 0 || slotIndex >= MaxSlots)
        {
            throw new ArgumentOutOfRangeException(nameof(slotIndex), $"Slot index must be between 0 and {MaxSlots - 1}.");
        }
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }
}