using System;
using System.Text;
using Xunit;
using Pentarchy.Engine.Core.Memory;

namespace Pentarchy.Engine.Core.Tests.Memory;

/// <summary>
/// Execution validation suite for the off-heap UnmanagedBlobArena and 8-byte BlobHandle.
/// Verifies single-tier and multi-tier slab allocation, ABA generation stamps, handle serialization,
/// boundary sizing, and disposal guardrails.
/// </summary>
public class UnmanagedBlobArenaTests
{
    [Fact]
    public void AllocateAndRead_Should_RoundTripPayloadWithoutManagedHeapRetention()
    {
        using UnmanagedBlobArena arena = new UnmanagedBlobArena(blockSize: 128, blockCount: 4);
        byte[] expected = Encoding.UTF8.GetBytes("Off-heap dynamic dialogue string.");

        BlobHandle handle = arena.Allocate(expected);
        ReadOnlySpan<byte> actual = arena.Read(handle);

        Assert.False(handle.IsNull);
        Assert.Equal(expected.Length, handle.Length);
        Assert.Equal(1, handle.Generation);
        Assert.Equal(expected, actual.ToArray());
    }

    [Fact]
    public void Allocate_Should_AcceptExactBlockSizeBoundaryPayload()
    {
        // L2-EC-013 & L2-EC-028: Payload matching blockSize exactly must succeed
        const int blockSize = 64;
        using UnmanagedBlobArena arena = new UnmanagedBlobArena(blockSize: blockSize, blockCount: 2);

        byte[] exactPayload = new byte[blockSize];
        for (int i = 0; i < exactPayload.Length; i++)
        {
            exactPayload[i] = (byte)(i & 0xFF);
        }

        BlobHandle handle = arena.Allocate(exactPayload);
        Assert.Equal(blockSize, handle.Length);
        Assert.Equal(exactPayload, arena.Read(handle).ToArray());
    }

    [Fact]
    public void MultiTierArena_Should_RouteVariablePayloadsAcrossTiers()
    {
        // L2-EC-013, L2-EC-014 & L2-EC-015: Route payloads across 64B, 256B, 1024B, and 4096B tiers
        using UnmanagedBlobArena arena = new UnmanagedBlobArena(UnmanagedBlobArena.DefaultMultiTierConfig(blocksPerTier: 8));

        byte[] small = new byte[32];
        byte[] medium = new byte[200];
        byte[] large = new byte[800];
        byte[] xlarge = new byte[3000];

        small.AsSpan().Fill(0x11);
        medium.AsSpan().Fill(0x22);
        large.AsSpan().Fill(0x33);
        xlarge.AsSpan().Fill(0x44);

        BlobHandle hSmall = arena.Allocate(small);
        BlobHandle hMedium = arena.Allocate(medium);
        BlobHandle hLarge = arena.Allocate(large);
        BlobHandle hXLarge = arena.Allocate(xlarge);

        Assert.Equal(small, arena.Read(hSmall).ToArray());
        Assert.Equal(medium, arena.Read(hMedium).ToArray());
        Assert.Equal(large, arena.Read(hLarge).ToArray());
        Assert.Equal(xlarge, arena.Read(hXLarge).ToArray());

        arena.Free(hSmall);
        arena.Free(hMedium);
        arena.Free(hLarge);
        arena.Free(hXLarge);

        Assert.Equal(arena.BlockCount, arena.AvailableBlocks);
    }

    [Fact]
    public void BlobHandle_Should_SerializeAndDeserializeIn8Bytes()
    {
        BlobHandle original = new BlobHandle(Offset: 512, Length: 64, Generation: 7);
        Span<byte> slotSlice = stackalloc byte[BlobHandle.SizeInBytes];

        original.WriteTo(slotSlice);
        BlobHandle rehydrated = BlobHandle.ReadFrom(slotSlice);

        Assert.Equal(original, rehydrated);
    }

    [Fact]
    public void Free_Should_ReclaimBlockAndInvalidateDanglingHandles()
    {
        using UnmanagedBlobArena arena = new UnmanagedBlobArena(blockSize: 64, blockCount: 2);
        byte[] firstPayload = Encoding.UTF8.GetBytes("Entity A Inventory");
        byte[] secondPayload = Encoding.UTF8.GetBytes("Entity B Inventory");

        BlobHandle staleHandle = arena.Allocate(firstPayload);
        arena.Free(staleHandle);

        // Reallocate the exact same slab block to a new owner
        BlobHandle freshHandle = arena.Allocate(secondPayload);

        Assert.Equal(staleHandle.Offset, freshHandle.Offset);
        Assert.Equal(2, freshHandle.Generation);

        // Attempting to read using the old handle must throw an ABA mismatch
        Assert.Throws<InvalidOperationException>(() => arena.Read(staleHandle));

        // Double-freeing the stale handle must safely no-op without corrupting the fresh owner
        arena.Free(staleHandle);
        Assert.Equal(secondPayload, arena.Read(freshHandle).ToArray());
    }

    [Fact]
    public void Allocate_Should_ThrowWhenArenaBlocksAreExhausted()
    {
        using UnmanagedBlobArena arena = new UnmanagedBlobArena(blockSize: 64, blockCount: 2);
        byte[] data = new byte[16];

        _ = arena.Allocate(data);
        _ = arena.Allocate(data);

        Assert.Equal(0, arena.AvailableBlocks);
        Assert.Throws<InvalidOperationException>(() => arena.Allocate(data));
    }

    [Fact]
    public void ReadAndFree_Should_HandleNullOrEmptyHandlesGracefully()
    {
        using UnmanagedBlobArena arena = new UnmanagedBlobArena(blockSize: 64, blockCount: 2);

        BlobHandle emptyHandle = arena.Allocate(ReadOnlySpan<byte>.Empty);
        Assert.True(emptyHandle.IsNull);
        Assert.True(arena.Read(emptyHandle).IsEmpty);

        // Freeing a default/null handle must not throw
        arena.Free(default);
        Assert.Equal(2, arena.AvailableBlocks);
    }

    [Fact]
    public void Dispose_Should_PreventSubsequentOperations()
    {
        UnmanagedBlobArena arena = new UnmanagedBlobArena(blockSize: 64, blockCount: 2);
        BlobHandle handle = arena.Allocate(new byte[] { 1, 2, 3 });

        arena.Dispose();

        Assert.Throws<ObjectDisposedException>(() => arena.Read(handle));
        Assert.Throws<ObjectDisposedException>(() => arena.Allocate(new byte[] { 4 }));
        Assert.Throws<ObjectDisposedException>(() => arena.Free(handle));
    }

    [Fact]
    public void Adversarial_SingleTierArena_RejectsPayloadExceedingBlockSize()
    {
        // L2-EC-013: In a single-tier 256B arena, an 800B payload exceeds the configured ceiling
        using UnmanagedBlobArena arena = new UnmanagedBlobArena(blockSize: 256, blockCount: 64);
        byte[] largePath = new byte[800];

        Assert.Throws<ArgumentException>(() => arena.Allocate(largePath));
    }

    [Fact]
    public void TryMethods_Should_AllocateCopyOutAndFreeWithoutThrowing()
    {
        using var arena = new UnmanagedBlobArena(blockSize: 64, blockCount: 1);
        Assert.True(arena.IsCacheLineAligned);

        byte[] payload = Encoding.UTF8.GetBytes("Safe copy-out payload");
        Assert.True(arena.TryAllocate(payload, out BlobHandle handle));
        Assert.False(arena.TryAllocate(payload, out _)); // Exhausted

        Span<byte> smallDest = stackalloc byte[4];
        Assert.False(arena.TryRead(handle, smallDest, out _));

        Span<byte> dest = stackalloc byte[64];
        Assert.True(arena.TryRead(handle, dest, out int bytesWritten));
        Assert.Equal(payload.Length, bytesWritten);
        Assert.Equal(payload, dest.Slice(0, bytesWritten).ToArray());

        Assert.True(arena.TryFree(handle));
        Assert.False(arena.TryFree(handle)); // Stale handle
        Assert.False(arena.TryRead(handle, dest, out _));
    }
}