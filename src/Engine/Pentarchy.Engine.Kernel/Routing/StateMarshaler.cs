using System;
using System.Text;
using Pentarchy.Engine.Core.Memory;
using Pentarchy.Engine.Core.Primitives;

namespace Pentarchy.Engine.Kernel.Routing;

/// <summary>
/// Translates logical attributes, graph edges, and variable-length UTF-8 strings or binary blobs
/// across Level 2's fixed 32-byte MemoryPage slots and multi-tier UnmanagedBlobArena slabs.
/// </summary>
public sealed class StateMarshaler
{
    // 0xFF is never valid in UTF-8, making byte[31] == 0xFF an unambiguous discriminator
    // between an inline 32-byte UTF-8 MetadataTag and an 8-byte off-heap BlobHandle pointer.
    private const byte BlobSlotMarker = 0xFF;
    private const int BlobMarkerOffset = MemoryPage.SlotSize - 1;

    private readonly WorldStateRegistry _registry;
    private readonly UnmanagedBlobArena _blobArena;
    private readonly EntityStateDirectory _directory;
    private readonly DoubleBufferedWorldState? _doubleBuffer;
    private readonly PageMutationJournal? _journal;

    public StateMarshaler(
        WorldStateRegistry registry,
        UnmanagedBlobArena blobArena,
        EntityStateDirectory directory,
        PageMutationJournal? journal = null)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _blobArena = blobArena ?? throw new ArgumentNullException(nameof(blobArena));
        _directory = directory ?? throw new ArgumentNullException(nameof(directory));
        _journal = journal;
    }

    public StateMarshaler(
        DoubleBufferedWorldState doubleBuffer,
        EntityStateDirectory directory,
        PageMutationJournal? journal = null)
    {
        _doubleBuffer = doubleBuffer ?? throw new ArgumentNullException(nameof(doubleBuffer));
        _registry = doubleBuffer.Live;
        _blobArena = doubleBuffer.BlobArena ?? throw new ArgumentException("DoubleBufferedWorldState must have a BlobArena attached.", nameof(doubleBuffer));
        _directory = directory ?? throw new ArgumentNullException(nameof(directory));
        _journal = journal;
    }

    /// <summary>
    /// Writes a quantitative attribute into a newly acquired slot on an entity's Mode 0 page.
    /// </summary>
    public RoutingRegister WriteAttribute(ulong entityId, string key, double value)
    {
        AttributeTuple tuple = new AttributeTuple(key, value);
        RoutingRegister reg = _directory.AcquireSlot(entityId, pageTypeMode: 0, out byte slotGen);
        _journal?.RecordSlot(_registry, reg.PageId, reg.SlotIndex);

        if (!_registry.TryCommitAttribute(reg.PageId, reg.SlotIndex, reg.PageGeneration, slotGen, tuple))
        {
            throw new InvalidOperationException($"Failed to commit attribute '{key}' to {reg}.");
        }

        return reg;
    }

    /// <summary>
    /// Overwrites an existing attribute slot in-place after verifying PageGeneration.
    /// </summary>
    public void UpdateAttribute(RoutingRegister register, string key, double value)
    {
        ValidateRegisterMode(register, expectedMode: 0);
        AttributeTuple tuple = new AttributeTuple(key, value);

        MemoryPage page = _registry.GetPage(register.PageId);
        if (page.PageGeneration != register.PageGeneration || !page.IsSlotActive(register.SlotIndex))
        {
            throw new InvalidOperationException($"Cannot update inactive or stale attribute register {register}.");
        }

        _journal?.RecordSlot(_registry, register.PageId, register.SlotIndex);
        _registry.CommitAttribute(register.PageId, register.SlotIndex, tuple);
    }

    /// <summary>
    /// Writes a relational graph edge into a newly acquired slot on an entity's Mode 2 page.
    /// </summary>
    public RoutingRegister WriteEdge(ulong entityId, GraphEdge edge)
    {
        RoutingRegister reg = _directory.AcquireSlot(entityId, pageTypeMode: 2, out byte slotGen);

        if (!_registry.TryCommitEdge(reg.PageId, reg.SlotIndex, reg.PageGeneration, slotGen, edge))
        {
            throw new InvalidOperationException($"Failed to commit GraphEdge to {reg}.");
        }

        return reg;
    }

    /// <summary>
    /// Automatically routes UTF-8 text either inline into a 32-byte MetadataTag slot (<= 32 UTF-8 bytes)
    /// or off-heap into UnmanagedBlobArena (> 32 UTF-8 bytes) with an 8-byte BlobHandle pointer.
    /// </summary>
    public RoutingRegister WriteText(ulong entityId, string text)
    {
        if (text == null)
        {
            throw new ArgumentNullException(nameof(text));
        }

        int utf8ByteCount = Encoding.UTF8.GetByteCount(text);

        if (utf8ByteCount <= MetadataTag.MaxTagSize)
        {
            MetadataTag tag = new MetadataTag(text);
            RoutingRegister reg = _directory.AcquireSlot(entityId, pageTypeMode: 1, out byte slotGen);
            _journal?.RecordSlot(_registry, reg.PageId, reg.SlotIndex);

            if (!_registry.TryCommitTag(reg.PageId, reg.SlotIndex, reg.PageGeneration, slotGen, tag))
            {
                throw new InvalidOperationException($"Failed to commit inline MetadataTag to {reg}.");
            }

            return reg;
        }

        if (utf8ByteCount > _blobArena.MaxPayloadSize)
        {
            throw new ArgumentException(
                $"Text UTF-8 payload ({utf8ByteCount} bytes) exceeds blob arena ceiling ({_blobArena.MaxPayloadSize} bytes).",
                nameof(text));
        }

        byte[] rentedBuffer = utf8ByteCount <= 4096 ? Array.Empty<byte>() : new byte[utf8ByteCount];
        Span<byte> utf8Span = utf8ByteCount <= 4096
            ? stackalloc byte[utf8ByteCount]
            : rentedBuffer.AsSpan(0, utf8ByteCount);

        Encoding.UTF8.GetBytes(text, utf8Span);

        BlobHandle handle = _blobArena.Allocate(utf8Span);
        try
        {
            RoutingRegister reg = _directory.AcquireSlot(entityId, pageTypeMode: 1, out _);
            _journal?.RecordSlot(_registry, reg.PageId, reg.SlotIndex);
            WriteBlobHandleSlot(reg, handle);
            return reg;
        }
        catch
        {
            _blobArena.Free(handle);
            throw;
        }
    }

    /// <summary>
    /// Atomically updates an existing Mode 1 text slot, seamlessly transitioning between
    /// inline MetadataTag storage and off-heap UnmanagedBlobArena storage without leaking handles.
    /// </summary>
    public void UpdateText(RoutingRegister register, string newText)
    {
        if (newText == null)
        {
            throw new ArgumentNullException(nameof(newText));
        }

        ValidateRegisterMode(register, expectedMode: 1);

        MemoryPage page = _registry.GetPage(register.PageId);
        if (page.PageGeneration != register.PageGeneration || !page.IsSlotActive(register.SlotIndex))
        {
            throw new InvalidOperationException($"Cannot update inactive or stale text register {register}.");
        }

        // Capture any prior BlobHandle before overwriting the slot
        BlobHandle previousHandle = TryExtractBlobHandle(page.GetSlotReadOnlySpan(register.SlotIndex), out BlobHandle existing)
            ? existing
            : default;

        int utf8ByteCount = Encoding.UTF8.GetByteCount(newText);

        if (utf8ByteCount <= MetadataTag.MaxTagSize)
        {
            _journal?.RecordSlot(_registry, register.PageId, register.SlotIndex);
            _registry.CommitTag(register.PageId, register.SlotIndex, new MetadataTag(newText));
            if (!previousHandle.IsNull)
            {
                RetireOrFreeBlob(previousHandle);
            }
            return;
        }

        if (utf8ByteCount > _blobArena.MaxPayloadSize)
        {
            throw new ArgumentException(
                $"Text UTF-8 payload ({utf8ByteCount} bytes) exceeds blob arena ceiling ({_blobArena.MaxPayloadSize} bytes).",
                nameof(newText));
        }

        byte[] rentedBuffer = utf8ByteCount <= 4096 ? Array.Empty<byte>() : new byte[utf8ByteCount];
        Span<byte> utf8Span = utf8ByteCount <= 4096
            ? stackalloc byte[utf8ByteCount]
            : rentedBuffer.AsSpan(0, utf8ByteCount);

        Encoding.UTF8.GetBytes(newText, utf8Span);

        // Allocate new blob first, swap the slot pointer, then free the old blob
        BlobHandle nextHandle = _blobArena.Allocate(utf8Span);
        try
        {
            _journal?.RecordSlot(_registry, register.PageId, register.SlotIndex);
            WriteBlobHandleSlot(register, nextHandle);
        }
        catch
        {
            _blobArena.Free(nextHandle);
            throw;
        }

        if (!previousHandle.IsNull)
        {
            RetireOrFreeBlob(previousHandle);
        }
    }

    /// <summary>
    /// Reads a text value from a Mode 1 register whether stored inline or in UnmanagedBlobArena.
    /// Returns false without throwing if the register is stale, vacant, or its backing blob is invalid.
    /// </summary>
    public bool TryReadText(RoutingRegister register, out string text)
    {
        text = string.Empty;
        if (!register.IsValid || register.PageTypeMode != 1 || register.PageId >= (uint)_registry.Capacity)
        {
            return false;
        }

        MemoryPage page = _registry.GetPage(register.PageId);
        if (page.PageGeneration != register.PageGeneration ||
            page.PageTypeMode != 1 ||
            !page.IsSlotActive(register.SlotIndex))
        {
            return false;
        }

        ReadOnlySpan<byte> slotData = page.GetSlotReadOnlySpan(register.SlotIndex);
        if (TryExtractBlobHandle(slotData, out BlobHandle handle))
        {
            if (handle.IsNull)
            {
                text = string.Empty;
                return true;
            }

            byte[] rented = handle.Length <= 4096 ? Array.Empty<byte>() : new byte[handle.Length];
            Span<byte> buffer = handle.Length <= 4096
                ? stackalloc byte[handle.Length]
                : rented.AsSpan(0, handle.Length);

            if (!_blobArena.TryRead(handle, buffer, out int bytesRead))
            {
                return false;
            }

            text = Encoding.UTF8.GetString(buffer.Slice(0, bytesRead));
            return true;
        }

        if (!MetadataTag.TryDeserialize(slotData, out MetadataTag tag))
        {
            return false;
        }

        text = tag.Value;
        return true;
    }

    /// <summary>
    /// Releases a single slot and automatically frees any backing off-heap BlobHandle.
    /// </summary>
    public void ReleaseSlot(RoutingRegister register)
    {
        if (!register.IsValid)
        {
            throw new ArgumentException("Cannot release an invalid RoutingRegister.", nameof(register));
        }

        MemoryPage page = _registry.GetPage(register.PageId);
        if (page.PageGeneration == register.PageGeneration &&
            page.PageTypeMode == 1 &&
            page.IsSlotActive(register.SlotIndex) &&
            TryExtractBlobHandle(page.GetSlotReadOnlySpan(register.SlotIndex), out BlobHandle handle) &&
            !handle.IsNull)
        {
            RetireOrFreeBlob(handle);
        }

        _directory.ReleaseSlot(register);
    }

    /// <summary>
    /// Releases all state owned by an entity across all page modes and frees all associated blobs.
    /// </summary>
    public void ReleaseEntity(ulong entityId)
    {
        _directory.ReleaseEntity(entityId, (mode, slotData) =>
        {
            if (mode == 1 && TryExtractBlobHandle(slotData, out BlobHandle handle) && !handle.IsNull)
            {
                RetireOrFreeBlob(handle);
            }
        });
    }

    private void RetireOrFreeBlob(BlobHandle handle)
    {
        if (_doubleBuffer != null)
        {
            _doubleBuffer.RetireBlob(handle);
        }
        else
        {
            _blobArena.Free(handle);
        }
    }

    private void WriteBlobHandleSlot(RoutingRegister register, BlobHandle handle)
    {
        Span<byte> slotPayload = stackalloc byte[MemoryPage.SlotSize];
        slotPayload.Clear();
        handle.WriteTo(slotPayload);
        slotPayload[BlobMarkerOffset] = BlobSlotMarker;

        MemoryPage page = _registry.GetPage(register.PageId);
        page.AllocateSlot(register.SlotIndex, slotPayload);
        _registry.MarkDirty(register.PageId);
    }

    private static bool TryExtractBlobHandle(ReadOnlySpan<byte> slotData, out BlobHandle handle)
    {
        if (slotData.Length == MemoryPage.SlotSize && slotData[BlobMarkerOffset] == BlobSlotMarker)
        {
            handle = BlobHandle.ReadFrom(slotData.Slice(0, BlobHandle.SizeInBytes));
            return true;
        }

        handle = default;
        return false;
    }

    private static void ValidateRegisterMode(RoutingRegister register, byte expectedMode)
    {
        if (!register.IsValid)
        {
            throw new ArgumentException("RoutingRegister is invalid or uninitialized.", nameof(register));
        }

        if (register.PageTypeMode != expectedMode)
        {
            throw new InvalidOperationException(
                $"Register typology mismatch: expected mode {expectedMode}, got mode {register.PageTypeMode}.");
        }
    }
}