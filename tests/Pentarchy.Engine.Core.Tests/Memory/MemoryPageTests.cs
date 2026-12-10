using System;
using System.Buffers.Binary;
using Xunit;
using Pentarchy.Engine.Core.Memory;

namespace Pentarchy.Engine.Core.Tests.Memory;

/// <summary>
/// Execution validation suite for the MemoryPage infrastructure element.
/// Verifies 64-byte header coordinate tracking, page/slot generations, bitmask calculations,
/// slot clearing on free, surgical rollback snapshots, and deterministic disposal.
/// </summary>
public class MemoryPageTests
{
    [Fact]
    public void Constructor_Should_InitializeWithPristineCacheAlignedMetadata()
    {
        uint expectedPageId = 42;
        ulong expectedEntityId = 18446744073709551614;
        byte expectedMode = 2;

        using MemoryPage page = new MemoryPage(expectedPageId, expectedEntityId, expectedMode);

        Assert.Equal(expectedPageId, page.PageId);
        Assert.Equal(expectedEntityId, page.EntityId);
        Assert.Equal(expectedMode, page.PageTypeMode);
        Assert.Equal((ushort)1, page.PageGeneration);
        Assert.Equal(0U, page.AllocationMask);
        Assert.True(page.IsEmpty);
    }

    [Fact]
    public void MetadataProperties_Should_MapToExactBinaryOffsets()
    {
        using MemoryPage page = new MemoryPage(0, 0, 0);

        page.PageId       = 0x11223344;
        page.EntityId     = 0xAABBCCDDEEFF0011;
        page.PageTypeMode = 0x7F;

        ReadOnlySpan<byte> rawBytes = page.ReadOnlyBufferSpan;

        // Bytes 0..3: PageId (Little Endian)
        Assert.Equal(0x44, rawBytes[0]);
        Assert.Equal(0x11, rawBytes[3]);

        // Bytes 4..11: EntityId (Little Endian)
        Assert.Equal(0x11, rawBytes[4]);
        Assert.Equal(0xAA, rawBytes[11]);

        // Byte 16: Structural Typology Mode
        Assert.Equal(0x7F, rawBytes[16]);

        // Bytes 50..51: PageGeneration (Little Endian)
        ushort readBackGen = BinaryPrimitives.ReadUInt16LittleEndian(rawBytes.Slice(50, 2));
        Assert.Equal(page.PageGeneration, readBackGen);
    }

    [Fact]
    public void AllocateAndFree_Should_ToggleAllocationMaskClearSlotAndIncrementAbaGeneration()
    {
        using MemoryPage page = new MemoryPage(0, 0, 0);
        Span<byte> dummyPrimitive = stackalloc byte[MemoryPage.SlotSize];
        dummyPrimitive.Fill(0xAA);

        Assert.Equal(0, page.GetSlotGeneration(0));
        Assert.False(page.IsSlotActive(0));

        // Allocate Slot 0 and Slot 5
        page.AllocateSlot(0, dummyPrimitive);
        page.AllocateSlot(5, dummyPrimitive);

        Assert.True(page.IsSlotActive(0));
        Assert.True(page.IsSlotActive(5));
        Assert.Equal(33U, page.AllocationMask);

        // Free Slot 0 -> Bit clears, slot bytes zeroed, and ABA generation increments from 0 to 1
        page.FreeSlot(0);

        Assert.False(page.IsSlotActive(0));
        Assert.True(page.IsSlotActive(5));
        Assert.Equal(32U, page.AllocationMask);
        Assert.Equal(1, page.GetSlotGeneration(0));
        Assert.Equal(0, page.GetSlotGeneration(5));

        foreach (byte b in page.GetSlotReadOnlySpan(0))
        {
            Assert.Equal(0x00, b);
        }

        // Double-freeing an inactive slot must NOT increment generation again
        page.FreeSlot(0);
        Assert.Equal(1, page.GetSlotGeneration(0));
    }

    [Fact]
    public void SlotSpanSlicing_Should_SupportSurgicalRollbackWithoutTouchingNeighbors()
    {
        // L2-EC-009 & L2-EC-022: Rollback on Slot 3 must not disturb Slot 2 or Slot 4
        using MemoryPage page = new MemoryPage(0, 0, 0);
        Span<byte> slot2Data = stackalloc byte[MemoryPage.SlotSize];
        Span<byte> slot3Data = stackalloc byte[MemoryPage.SlotSize];
        Span<byte> slot4Data = stackalloc byte[MemoryPage.SlotSize];

        slot2Data.Fill(0x22);
        slot3Data.Fill(0x33);
        slot4Data.Fill(0x44);

        page.AllocateSlot(2, slot2Data);
        page.AllocateSlot(3, slot3Data);
        page.AllocateSlot(4, slot4Data);

        Span<byte> snapshot = stackalloc byte[MemoryPage.SlotSize];
        page.GetSlotReadOnlySpan(3).CopyTo(snapshot);

        // Rogue write on Slot 3
        page.GetSlotMutableSpan(3).Fill(0xFF);
        Assert.Equal(0xFF, page.GetSlotReadOnlySpan(3)[0]);

        // Rollback Slot 3 only
        snapshot.CopyTo(page.GetSlotMutableSpan(3));
        Assert.Equal(0x33, page.GetSlotReadOnlySpan(3)[0]);
        Assert.Equal(0x22, page.GetSlotReadOnlySpan(2)[0]);
        Assert.Equal(0x44, page.GetSlotReadOnlySpan(4)[0]);
    }

    [Fact]
    public void AllocateSlot_Should_IsolatePayloadToExactMemorySlotCoordinates()
    {
        using MemoryPage page = new MemoryPage(0, 0, 0);
        Span<byte> sourcePayload = stackalloc byte[MemoryPage.SlotSize];
        sourcePayload.Fill(0xBB);

        int targetSlot = 2;
        int expectedPhysicalOffset = 128; // 64 + (2 * 32)

        page.AllocateSlot(targetSlot, sourcePayload);

        ReadOnlySpan<byte> rawSlotSlice = page.ReadOnlyBufferSpan.Slice(expectedPhysicalOffset, MemoryPage.SlotSize);
        foreach (byte b in rawSlotSlice)
        {
            Assert.Equal(0xBB, b);
        }

        Assert.Equal(0x00, page.ReadOnlyBufferSpan[expectedPhysicalOffset - 1]);
    }

    [Theory]
    [InlineData(0, 4)]
    [InlineData(11, 1)]
    [InlineData(12, 4)]
    [InlineData(16, 1)]
    [InlineData(20, 30)]
    [InlineData(63, 1)]
    public void DirectWriteAndRead_Should_ThrowException_When_ViolatingHeaderGuardrails(int illegalOffset, int length)
    {
        using MemoryPage page = new MemoryPage(0, 0, 0);
        byte[] dummyData = new byte[length];

        Assert.Throws<ArgumentOutOfRangeException>(() => page.Write(illegalOffset, dummyData));
        Assert.Throws<ArgumentOutOfRangeException>(() => page.Read(illegalOffset, length));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(30)]
    public void SlotOperations_Should_ThrowException_When_SlotIndexIsOutOfBounds(int invalidSlotIndex)
    {
        using MemoryPage page = new MemoryPage(0, 0, 0);
        byte[] dummyData = new byte[MemoryPage.SlotSize];

        Assert.Throws<ArgumentOutOfRangeException>(() => page.AllocateSlot(invalidSlotIndex, dummyData));
        Assert.Throws<ArgumentOutOfRangeException>(() => page.FreeSlot(invalidSlotIndex));
        Assert.Throws<ArgumentOutOfRangeException>(() => page.IsSlotActive(invalidSlotIndex));
    }

    [Fact]
    public void Dispose_Should_PreventSubsequentBufferAccess()
    {
        MemoryPage page = new MemoryPage(0, 1, 0);
        page.Dispose();

        Assert.Throws<ObjectDisposedException>(() => _ = page.ReadOnlyBufferSpan);
        Assert.Throws<ObjectDisposedException>(() => _ = page.BufferSpan);
    }

    [Fact]
    public void Adversarial_ByteAbaCounter_CollidesAfter256FreeCycles()
    {
        // L2-EC-005 & L2-EC-006: Capture generation at stamp 1, cycle 256 frees on a 1-byte counter,
        // and show the wrapped stamp collides with the captured stamp.
        using var page = new MemoryPage(0, 1, 0);
        Span<byte> data = stackalloc byte[MemoryPage.SlotSize];
        data.Fill(0x55);

        page.AllocateSlot(0, data);
        page.FreeSlot(0);
        byte capturedGeneration = page.GetSlotGeneration(0); // 1

        for (int i = 0; i < 256; i++)
        {
            page.AllocateSlot(0, data);
            page.FreeSlot(0);
        }

        Assert.Equal(capturedGeneration, page.GetSlotGeneration(0));
    }

    [Fact]
    public void Page_Should_BeCacheLineAlignedAndSupportBitmaskSlotDiscoveryAndClear()
    {
        using var page = new MemoryPage(0, 1, 0);
        Assert.True(page.IsCacheLineAligned);

        Span<byte> data = stackalloc byte[MemoryPage.SlotSize];
        data.Fill(0xAB);

        Assert.True(page.TryFindFreeSlot(out int firstFree));
        Assert.Equal(0, firstFree);
        page.AllocateSlot(0, data);

        Assert.True(page.TryFindFreeSlot(out int secondFree));
        Assert.Equal(1, secondFree);

        page.ClearAllSlots();
        Assert.True(page.IsEmpty);
        Assert.Equal(1, page.GetSlotGeneration(0));
        Assert.Equal(0, page.GetSlotGeneration(1));
    }
}