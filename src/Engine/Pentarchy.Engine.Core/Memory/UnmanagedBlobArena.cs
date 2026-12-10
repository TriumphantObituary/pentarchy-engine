using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace Pentarchy.Engine.Core.Memory;

/// <summary>
/// An 8-byte (64-bit) compact handle stored inside a standard 32-byte MemoryPage slot
/// to reference variable-length payloads living inside the UnmanagedBlobArena.
/// </summary>
/// <remarks>
/// BIT LAYOUT (8 Bytes Total):
/// - Bytes 00-03 (4B): uint EncodedOffset (Bits 0-27: byte offset within tier slab; Bits 28-31: tier index)
/// - Bytes 04-05 (2B): ushort Length (Exact byte length of active payload)
/// - Bytes 06-07 (2B): ushort Generation (16-bit ABA safety stamp, non-zero when active)
/// </remarks>
public readonly record struct BlobHandle(uint Offset, ushort Length, ushort Generation)
{
    public const int SizeInBytes = 8;

    private const int TierShift = 28;
    private const uint OffsetMask = 0x0FFF_FFFFU;

    public bool IsNull => Length == 0;

    internal int TierIndex => (int)(Offset >> TierShift);

    internal uint RawSlabOffset => Offset & OffsetMask;

    internal static uint EncodeOffset(int tierIndex, uint slabOffset)
    {
        if (tierIndex < 0 || tierIndex > 0xF)
        {
            throw new ArgumentOutOfRangeException(nameof(tierIndex), "Tier index must fit within 4 bits (0..15).");
        }

        if (slabOffset > OffsetMask)
        {
            throw new ArgumentOutOfRangeException(nameof(slabOffset), "Slab offset exceeds 28-bit handle offset capacity.");
        }

        return ((uint)tierIndex << TierShift) | (slabOffset & OffsetMask);
    }

    public void WriteTo(Span<byte> destination)
    {
        if (destination.Length < SizeInBytes)
        {
            throw new ArgumentException($"Destination requires at least {SizeInBytes} bytes.", nameof(destination));
        }

        BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(0, 4), Offset);
        BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(4, 2), Length);
        BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(6, 2), Generation);
    }

    public static BlobHandle ReadFrom(ReadOnlySpan<byte> source)
    {
        if (source.Length < SizeInBytes)
        {
            throw new ArgumentException($"Source requires at least {SizeInBytes} bytes.", nameof(source));
        }

        uint offset = BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(0, 4));
        ushort length = BinaryPrimitives.ReadUInt16LittleEndian(source.Slice(4, 2));
        ushort generation = BinaryPrimitives.ReadUInt16LittleEndian(source.Slice(6, 2));

        return new BlobHandle(offset, length, generation);
    }
}

/// <summary>
/// Multi-tier (or single-tier) off-heap slab arena for variable-length data.
/// Keeps dynamic payloads off the managed GC heap with O(1) allocation and 16-bit ABA protection.
/// </summary>
public sealed unsafe class UnmanagedBlobArena : IDisposable
{
    private sealed class SlabTier : IDisposable
    {
        public readonly int BlockSize;
        public readonly int BlockCount;
        public readonly AlignedNativeSlab Slab;
        public readonly byte* SlabPtr;
        public readonly ushort[] Generations;
        public readonly uint[] FreeBlocks;
        public readonly object SyncRoot = new();
        public int FreeTop;
        private bool _disposed;

        public SlabTier(int blockSize, int blockCount)
        {
            BlockSize = blockSize;
            BlockCount = blockCount;

            nuint totalBytes = checked((nuint)blockSize * (nuint)blockCount);
            Slab = new AlignedNativeSlab(totalBytes, AlignedNativeSlab.CacheLineSize);
            SlabPtr = Slab.Pointer;
            Generations = new ushort[blockCount];
            FreeBlocks = new uint[blockCount];
            FreeTop = blockCount;

            for (int i = 0; i < blockCount; i++)
            {
                Generations[i] = 1;
                FreeBlocks[blockCount - 1 - i] = (uint)i;
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            Slab.Dispose();
        }
    }

    private readonly record struct RetiredBlob(BlobHandle Handle, ulong RetiredEpoch);

    private readonly SlabTier[] _tiers;
    private readonly Queue<RetiredBlob> _retiredQueue = new(64);
    private readonly object _retireLock = new();
    private bool _disposed;

    public int BlockSize => _tiers[0].BlockSize;

    public int BlockCount
    {
        get
        {
            int total = 0;
            for (int i = 0; i < _tiers.Length; i++)
            {
                total += _tiers[i].BlockCount;
            }
            return total;
        }
    }

    public int AvailableBlocks
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            int total = 0;
            for (int i = 0; i < _tiers.Length; i++)
            {
                lock (_tiers[i].SyncRoot)
                {
                    total += _tiers[i].FreeTop;
                }
            }
            return total;
        }
    }

    public int PendingRetirementCount
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            lock (_retireLock)
            {
                return _retiredQueue.Count;
            }
        }
    }

    public int MaxPayloadSize => _tiers[^1].BlockSize;

    public bool IsCacheLineAligned
    {
        get
        {
            if (_disposed)
            {
                return false;
            }

            for (int i = 0; i < _tiers.Length; i++)
            {
                if (!_tiers[i].Slab.IsAligned64)
                {
                    return false;
                }
            }

            return true;
        }
    }

    /// <summary>
    /// Creates a single-tier arena for backwards compatibility and strict single-block tests.
    /// </summary>
    public UnmanagedBlobArena(int blockSize = 256, int blockCount = 4096)
    {
        ValidateTierArgs(blockSize, blockCount);
        _tiers = [new SlabTier(blockSize, blockCount)];
    }

    /// <summary>
    /// Creates a multi-tier arena across ascending block sizes (e.g., 64B, 256B, 1024B, 4096B).
    /// </summary>
    public UnmanagedBlobArena((int BlockSize, int BlockCount)[] tierSpecs)
    {
        ArgumentNullException.ThrowIfNull(tierSpecs);
        if (tierSpecs.Length == 0 || tierSpecs.Length > 16)
        {
            throw new ArgumentException("Tier specification count must be between 1 and 16.", nameof(tierSpecs));
        }

        _tiers = new SlabTier[tierSpecs.Length];
        try
        {
            for (int i = 0; i < tierSpecs.Length; i++)
            {
                ValidateTierArgs(tierSpecs[i].BlockSize, tierSpecs[i].BlockCount);
                if (i > 0 && tierSpecs[i].BlockSize <= tierSpecs[i - 1].BlockSize)
                {
                    throw new ArgumentException("Tier block sizes must be strictly ascending.", nameof(tierSpecs));
                }

                _tiers[i] = new SlabTier(tierSpecs[i].BlockSize, tierSpecs[i].BlockCount);
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public static (int BlockSize, int BlockCount)[] DefaultMultiTierConfig(int blocksPerTier = 1024) =>
    [
        (64, blocksPerTier),
        (256, blocksPerTier),
        (1024, blocksPerTier),
        (4096, blocksPerTier)
    ];

    public BlobHandle Allocate(ReadOnlySpan<byte> payload)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (payload.IsEmpty)
        {
            return default;
        }

        if (payload.Length > ushort.MaxValue)
        {
            throw new ArgumentException($"Payload length ({payload.Length}B) exceeds maximum handle length ({ushort.MaxValue}B).", nameof(payload));
        }

        int tierIndex = SelectTierForLength(payload.Length);
        if (tierIndex < 0)
        {
            throw new ArgumentException(
                $"Payload length ({payload.Length}B) exceeds maximum arena slab block size ({MaxPayloadSize}B).",
                nameof(payload));
        }

        if (!TryAllocateInTier(_tiers[tierIndex], tierIndex, payload, out BlobHandle handle))
        {
            throw new InvalidOperationException(
                $"UnmanagedBlobArena tier ({_tiers[tierIndex].BlockSize}B) exhausted. No free slab blocks available.");
        }

        return handle;
    }

    /// <summary>
    /// Attempts to allocate a payload without throwing on oversized input or tier exhaustion.
    /// </summary>
    public bool TryAllocate(ReadOnlySpan<byte> payload, out BlobHandle handle)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (payload.IsEmpty)
        {
            handle = default;
            return true;
        }

        if (payload.Length > ushort.MaxValue)
        {
            handle = default;
            return false;
        }

        int tierIndex = SelectTierForLength(payload.Length);
        if (tierIndex < 0)
        {
            handle = default;
            return false;
        }

        return TryAllocateInTier(_tiers[tierIndex], tierIndex, payload, out handle);
    }

    private static bool TryAllocateInTier(SlabTier tier, int tierIndex, ReadOnlySpan<byte> payload, out BlobHandle handle)
    {
        lock (tier.SyncRoot)
        {
            if (tier.FreeTop == 0)
            {
                handle = default;
                return false;
            }

            uint blockIndex = tier.FreeBlocks[--tier.FreeTop];
            uint slabOffset = blockIndex * (uint)tier.BlockSize;

            Span<byte> blockSpan = new Span<byte>(tier.SlabPtr + slabOffset, tier.BlockSize);
            blockSpan.Clear();
            payload.CopyTo(blockSpan);

            uint encodedOffset = BlobHandle.EncodeOffset(tierIndex, slabOffset);
            handle = new BlobHandle(encodedOffset, (ushort)payload.Length, tier.Generations[blockIndex]);
            return true;
        }
    }

    public ReadOnlySpan<byte> Read(BlobHandle handle)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (handle.IsNull)
        {
            return ReadOnlySpan<byte>.Empty;
        }

        SlabTier tier = ResolveTier(handle);
        lock (tier.SyncRoot)
        {
            ValidateBlock(tier, handle);
            return new ReadOnlySpan<byte>(tier.SlabPtr + handle.RawSlabOffset, handle.Length);
        }
    }

    /// <summary>
    /// Thread-safely copies the payload for a valid BlobHandle into a caller-provided span under the tier lock.
    /// </summary>
    public bool TryRead(BlobHandle handle, Span<byte> destination, out int bytesWritten)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        bytesWritten = 0;

        if (handle.IsNull)
        {
            return true;
        }

        int tierIndex = handle.TierIndex;
        if (tierIndex < 0 || tierIndex >= _tiers.Length)
        {
            return false;
        }

        SlabTier tier = _tiers[tierIndex];
        uint rawOffset = handle.RawSlabOffset;
        if (rawOffset % (uint)tier.BlockSize != 0 || handle.Length > tier.BlockSize || destination.Length < handle.Length)
        {
            return false;
        }

        uint blockIndex = rawOffset / (uint)tier.BlockSize;
        lock (tier.SyncRoot)
        {
            if (blockIndex >= (uint)tier.BlockCount || tier.Generations[blockIndex] != handle.Generation)
            {
                return false;
            }

            new ReadOnlySpan<byte>(tier.SlabPtr + rawOffset, handle.Length).CopyTo(destination);
            bytesWritten = handle.Length;
            return true;
        }
    }

    /// <summary>
    /// Non-mutating probe returning tier/block metadata for a valid, non-stale BlobHandle.
    /// </summary>
    public bool TryGetBlockInfo(BlobHandle handle, out int tierIndex, out int blockSize, out ushort generation)
    {
        tierIndex = 0;
        blockSize = 0;
        generation = 0;

        if (_disposed || handle.IsNull)
        {
            return false;
        }

        int resolvedTier = handle.TierIndex;
        if (resolvedTier < 0 || resolvedTier >= _tiers.Length)
        {
            return false;
        }

        SlabTier tier = _tiers[resolvedTier];
        uint rawOffset = handle.RawSlabOffset;
        if (rawOffset % (uint)tier.BlockSize != 0)
        {
            return false;
        }

        uint blockIndex = rawOffset / (uint)tier.BlockSize;
        lock (tier.SyncRoot)
        {
            if (blockIndex >= (uint)tier.BlockCount || tier.Generations[blockIndex] != handle.Generation)
            {
                return false;
            }

            tierIndex = resolvedTier;
            blockSize = tier.BlockSize;
            generation = tier.Generations[blockIndex];
            return true;
        }
    }

    public void Free(BlobHandle handle)
    {
        _ = TryFree(handle);
    }

    /// <summary>
    /// Defers freeing a BlobHandle until the standby snapshot epoch advances to or past <paramref name="epoch"/>.
    /// Keeps the block readable for concurrent Slow Bus snapshot readers until reclamation.
    /// </summary>
    public void Retire(BlobHandle handle, ulong epoch)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (handle.IsNull)
        {
            return;
        }

        lock (_retireLock)
        {
            _retiredQueue.Enqueue(new RetiredBlob(handle, epoch));
        }
    }

    /// <summary>
    /// Reclaims all retired blocks whose retirement epoch is less than or equal to <paramref name="safeEpoch"/>.
    /// Returns the number of blocks actually freed.
    /// </summary>
    public int ReclaimUpTo(ulong safeEpoch)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        int reclaimed = 0;
        while (true)
        {
            BlobHandle handleToFree;
            lock (_retireLock)
            {
                if (_retiredQueue.Count == 0 || _retiredQueue.Peek().RetiredEpoch > safeEpoch)
                {
                    break;
                }

                handleToFree = _retiredQueue.Dequeue().Handle;
            }

            if (TryFree(handleToFree))
            {
                reclaimed++;
            }
        }

        return reclaimed;
    }

    /// <summary>
    /// Attempts to free a BlobHandle, returning true if the block was active and reclaimed.
    /// </summary>
    public bool TryFree(BlobHandle handle)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (handle.IsNull)
        {
            return false;
        }

        int tierIndex = handle.TierIndex;
        if (tierIndex < 0 || tierIndex >= _tiers.Length)
        {
            return false;
        }

        SlabTier tier = _tiers[tierIndex];
        uint rawOffset = handle.RawSlabOffset;
        if (rawOffset % (uint)tier.BlockSize != 0)
        {
            return false;
        }

        uint blockIndex = rawOffset / (uint)tier.BlockSize;
        lock (tier.SyncRoot)
        {
            if (blockIndex >= (uint)tier.BlockCount || tier.Generations[blockIndex] != handle.Generation)
            {
                return false;
            }

            new Span<byte>(tier.SlabPtr + rawOffset, tier.BlockSize).Clear();

            ushort nextGen = (ushort)(tier.Generations[blockIndex] + 1);
            tier.Generations[blockIndex] = nextGen == 0 ? (ushort)1 : nextGen;

            tier.FreeBlocks[tier.FreeTop++] = blockIndex;
            return true;
        }
    }

    private int SelectTierForLength(int payloadLength)
    {
        for (int i = 0; i < _tiers.Length; i++)
        {
            if (payloadLength <= _tiers[i].BlockSize)
            {
                return i;
            }
        }

        return -1;
    }

    private SlabTier ResolveTier(BlobHandle handle)
    {
        int tierIndex = handle.TierIndex;
        if (tierIndex < 0 || tierIndex >= _tiers.Length)
        {
            throw new InvalidOperationException($"Corrupted BlobHandle: Invalid tier index {tierIndex}.");
        }

        return _tiers[tierIndex];
    }

    private static void ValidateBlock(SlabTier tier, BlobHandle handle)
    {
        uint rawOffset = handle.RawSlabOffset;
        if (rawOffset % (uint)tier.BlockSize != 0)
        {
            throw new InvalidOperationException("Corrupted BlobHandle: Offset is not aligned to slab block boundaries.");
        }

        uint blockIndex = rawOffset / (uint)tier.BlockSize;
        if (blockIndex >= (uint)tier.BlockCount)
        {
            throw new InvalidOperationException("Corrupted BlobHandle: Offset exceeds unmanaged arena bounds.");
        }

        if (tier.Generations[blockIndex] != handle.Generation)
        {
            throw new InvalidOperationException(
                $"Dangling BlobHandle detected! Expected generation {tier.Generations[blockIndex]}, got {handle.Generation}.");
        }
    }

    internal int TierCount => _tiers.Length;

    internal SlabTierTelemetry GetTierTelemetry(int tierIndex)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        SlabTier tier = _tiers[tierIndex];
        lock (tier.SyncRoot)
        {
            return new SlabTierTelemetry(
                BlockSize: tier.BlockSize,
                BlockCount: tier.BlockCount,
                AvailableBlocks: tier.FreeTop,
                UsedBlocks: tier.BlockCount - tier.FreeTop,
                IsCacheLineAligned: tier.Slab.IsAligned64);
        }
    }

    internal int GetSerializedPayloadSize()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        int size = 0;
        for (int i = 0; i < _tiers.Length; i++)
        {
            SlabTier t = _tiers[i];
            // BlockSize (4) + BlockCount (4) + FreeTop (4) + Generations (BlockCount * 2) + FreeBlocks (BlockCount * 4) + Slab (BlockCount * BlockSize)
            size = checked(size + 12 + (t.BlockCount * 2) + (t.BlockCount * 4) + (t.BlockCount * t.BlockSize));
        }
        return size;
    }

    internal void WriteSnapshotPayload(Span<byte> destination)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        int offset = 0;

        for (int i = 0; i < _tiers.Length; i++)
        {
            SlabTier tier = _tiers[i];
            lock (tier.SyncRoot)
            {
                BinaryPrimitives.WriteInt32LittleEndian(destination.Slice(offset, 4), tier.BlockSize);
                offset += 4;
                BinaryPrimitives.WriteInt32LittleEndian(destination.Slice(offset, 4), tier.BlockCount);
                offset += 4;
                BinaryPrimitives.WriteInt32LittleEndian(destination.Slice(offset, 4), tier.FreeTop);
                offset += 4;

                for (int b = 0; b < tier.BlockCount; b++)
                {
                    BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(offset, 2), tier.Generations[b]);
                    offset += 2;
                }

                for (int b = 0; b < tier.BlockCount; b++)
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(offset, 4), tier.FreeBlocks[b]);
                    offset += 4;
                }

                int slabBytes = tier.BlockCount * tier.BlockSize;
                tier.Slab.AsReadOnlySpan(slabBytes).CopyTo(destination.Slice(offset, slabBytes));
                offset += slabBytes;
            }
        }
    }

    internal bool TryRestoreSnapshotPayload(ReadOnlySpan<byte> source)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        int offset = 0;

        // First validate all tier headers & bounds before mutating
        int probeOffset = 0;
        for (int i = 0; i < _tiers.Length; i++)
        {
            if (probeOffset + 12 > source.Length)
            {
                return false;
            }

            int blockSize = BinaryPrimitives.ReadInt32LittleEndian(source.Slice(probeOffset, 4));
            int blockCount = BinaryPrimitives.ReadInt32LittleEndian(source.Slice(probeOffset + 4, 4));
            int freeTop = BinaryPrimitives.ReadInt32LittleEndian(source.Slice(probeOffset + 8, 4));
            probeOffset += 12;

            if (blockSize != _tiers[i].BlockSize || blockCount != _tiers[i].BlockCount || freeTop < 0 || freeTop > blockCount)
            {
                return false;
            }

            int tierDataBytes = (blockCount * 2) + (blockCount * 4) + (blockCount * blockSize);
            if (probeOffset + tierDataBytes > source.Length)
            {
                return false;
            }

            probeOffset += tierDataBytes;
        }

        if (probeOffset != source.Length)
        {
            return false;
        }

        lock (_retireLock)
        {
            _retiredQueue.Clear();
        }

        for (int i = 0; i < _tiers.Length; i++)
        {
            SlabTier tier = _tiers[i];
            lock (tier.SyncRoot)
            {
                offset += 8; // skip validated BlockSize, BlockCount
                tier.FreeTop = BinaryPrimitives.ReadInt32LittleEndian(source.Slice(offset, 4));
                offset += 4;

                for (int b = 0; b < tier.BlockCount; b++)
                {
                    tier.Generations[b] = BinaryPrimitives.ReadUInt16LittleEndian(source.Slice(offset, 2));
                    offset += 2;
                }

                for (int b = 0; b < tier.BlockCount; b++)
                {
                    tier.FreeBlocks[b] = BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(offset, 4));
                    offset += 4;
                }

                int slabBytes = tier.BlockCount * tier.BlockSize;
                source.Slice(offset, slabBytes).CopyTo(tier.Slab.AsSpan(slabBytes));
                offset += slabBytes;
            }
        }

        return true;
    }

    private static void ValidateTierArgs(int blockSize, int blockCount)
    {
        if (blockSize <= 0 || blockSize > ushort.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(blockSize), "Block size must be between 1 and 65,535 bytes.");
        }

        if (blockCount <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(blockCount), "Block count must be greater than zero.");
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        lock (_retireLock)
        {
            _retiredQueue.Clear();
        }
        for (int i = 0; i < _tiers.Length; i++)
        {
            _tiers[i]?.Dispose();
        }
    }
}