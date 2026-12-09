using System;
using System.Buffers.Binary;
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
            SlabPtr = (byte*)NativeMemory.AllocZeroed(totalBytes);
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
            if (SlabPtr != null)
            {
                NativeMemory.Free(SlabPtr);
            }
        }
    }

    private readonly SlabTier[] _tiers;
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

    public int MaxPayloadSize => _tiers[^1].BlockSize;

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

        SlabTier tier = _tiers[tierIndex];
        lock (tier.SyncRoot)
        {
            if (tier.FreeTop == 0)
            {
                throw new InvalidOperationException(
                    $"UnmanagedBlobArena tier ({tier.BlockSize}B) exhausted. No free slab blocks available.");
            }

            uint blockIndex = tier.FreeBlocks[--tier.FreeTop];
            uint slabOffset = blockIndex * (uint)tier.BlockSize;

            Span<byte> blockSpan = new Span<byte>(tier.SlabPtr + slabOffset, tier.BlockSize);
            blockSpan.Clear();
            payload.CopyTo(blockSpan);

            uint encodedOffset = BlobHandle.EncodeOffset(tierIndex, slabOffset);
            return new BlobHandle(encodedOffset, (ushort)payload.Length, tier.Generations[blockIndex]);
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

    public void Free(BlobHandle handle)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (handle.IsNull)
        {
            return;
        }

        int tierIndex = handle.TierIndex;
        if (tierIndex < 0 || tierIndex >= _tiers.Length)
        {
            return;
        }

        SlabTier tier = _tiers[tierIndex];
        uint rawOffset = handle.RawSlabOffset;
        if (rawOffset % (uint)tier.BlockSize != 0)
        {
            return;
        }

        uint blockIndex = rawOffset / (uint)tier.BlockSize;
        lock (tier.SyncRoot)
        {
            if (blockIndex >= (uint)tier.BlockCount || tier.Generations[blockIndex] != handle.Generation)
            {
                return;
            }

            new Span<byte>(tier.SlabPtr + rawOffset, tier.BlockSize).Clear();

            ushort nextGen = (ushort)(tier.Generations[blockIndex] + 1);
            tier.Generations[blockIndex] = nextGen == 0 ? (ushort)1 : nextGen;

            tier.FreeBlocks[tier.FreeTop++] = blockIndex;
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
        for (int i = 0; i < _tiers.Length; i++)
        {
            _tiers[i]?.Dispose();
        }
    }
}