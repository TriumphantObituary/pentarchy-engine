using System;
using Xunit;
using Pentarchy.Engine.Core.Primitives;

namespace Pentarchy.Engine.Core.Tests.Primitives;

/// <summary>
/// Execution validation suite for the MetadataTag qualitative primitive.
/// Enforces character-to-byte boundaries, zero-allocation serialization safety, boundary strings,
/// and memory-padding sanitation.
/// </summary>
public class MetadataTagTests
{
    [Fact]
    public void Constructor_Should_AcceptValidStrings()
    {
        string expectedTag = "Type:Enemy_Unit";

        MetadataTag tag = new MetadataTag(expectedTag);

        Assert.Equal(expectedTag, tag.Value);
    }

    [Fact]
    public void Constructor_Should_ThrowArgumentNullException_When_ValueIsNull()
    {
        Assert.Throws<ArgumentNullException>(() => new MetadataTag(null!));
    }

    [Theory]
    [InlineData("")]
    [InlineData("A")]
    [InlineData("1234567890123456789012345678901")] // 31 bytes
    public void Serialization_RoundTrip_Should_HandleEmptyAndBoundaryLengths(string boundaryTag)
    {
        // L2-EC-028: Verify empty string and minimum/boundary lengths round-trip cleanly
        MetadataTag original = new MetadataTag(boundaryTag);
        Span<byte> buffer = stackalloc byte[MetadataTag.MaxTagSize];

        original.Serialize(buffer);
        MetadataTag rehydrated = MetadataTag.Deserialize(buffer);

        Assert.Equal(original.Value, rehydrated.Value);
        Assert.Equal(original, rehydrated);
    }

    [Fact]
    public void Constructor_Should_ThrowArgumentException_When_TagExceeds32Bytes()
    {
        string massiveTag = "System:Module:Subsystem:LongTagOverflow";

        Assert.Throws<ArgumentException>(() => new MetadataTag(massiveTag));
    }

    [Fact]
    public void Constructor_Should_EnforceByteLimitsOnMultiByteUtf8Symbols()
    {
        // Each '💀' is 4 UTF-8 bytes: 8 * 4 = 32B (valid), 9 * 4 = 36B (invalid)
        string validSymbolTag = "💀💀💀💀💀💀💀💀";
        string invalidSymbolTag = "💀💀💀💀💀💀💀💀💀";

        var tag = new MetadataTag(validSymbolTag);
        Assert.Equal(validSymbolTag, tag.Value);

        Assert.Throws<ArgumentException>(() => new MetadataTag(invalidSymbolTag));
    }

    [Fact]
    public void Serialization_RoundTrip_Should_MaintainAbsoluteDataIntegrityBypassingHeap()
    {
        MetadataTag originalTag = new MetadataTag("Faction:Vanguard_Elite");
        Span<byte> preAllocatedBuffer = stackalloc byte[MetadataTag.MaxTagSize];

        originalTag.Serialize(preAllocatedBuffer);
        MetadataTag rehydratedTag = MetadataTag.Deserialize(preAllocatedBuffer);

        Assert.Equal(originalTag.Value, rehydratedTag.Value);
        Assert.Equal(originalTag, rehydratedTag);
    }

    [Fact]
    public void Serialize_Should_ThrowArgumentException_When_BufferIsTooSmall()
    {
        MetadataTag tag = new MetadataTag("Test:Tag");
        byte[] shortBuffer = new byte[31];

        Assert.Throws<ArgumentException>(() => tag.Serialize(shortBuffer));
    }

    [Fact]
    public void Deserialize_Should_ThrowArgumentException_When_BufferLengthIsIncorrect()
    {
        byte[] overflowBuffer = new byte[33];

        Assert.Throws<ArgumentException>(() => MetadataTag.Deserialize(overflowBuffer));
    }

    [Fact]
    public void Serialize_Should_CompletelyClearDestinationBufferPadding()
    {
        MetadataTag tag = new MetadataTag("ShortTag"); // Length 8
        Span<byte> buffer = stackalloc byte[MetadataTag.MaxTagSize];
        buffer.Fill(0xFF);

        tag.Serialize(buffer);

        for (int i = 8; i < MetadataTag.MaxTagSize; i++)
        {
            Assert.Equal(0x00, buffer[i]);
        }
    }

    [Fact]
    public void EqualityOverloads_Should_VerifyByValueBypassingBoxMechanics()
    {
        MetadataTag tagA = new MetadataTag("State:Active");
        MetadataTag tagB = new MetadataTag("State:Active");
        MetadataTag tagC = new MetadataTag("State:Dead");

        Assert.True(tagA == tagB);
        Assert.False(tagA == tagC);
        Assert.True(tagA != tagC);
        Assert.True(tagA.Equals(tagB));
        Assert.False(tagA.Equals(tagC));
        Assert.Equal(tagA.GetHashCode(), tagB.GetHashCode());
    }

    [Fact]
    public void DefaultStruct_Should_SerializeAndDeserializeSafely()
    {
        MetadataTag defaultTag = default;
        Span<byte> buffer = stackalloc byte[MetadataTag.SizeInBytes];

        Assert.Equal(string.Empty, defaultTag.Value);
        Assert.True(defaultTag.TrySerialize(buffer));
        Assert.True(MetadataTag.TryDeserialize(buffer, out MetadataTag rehydrated));
        Assert.Equal(defaultTag, rehydrated);
    }

    [Fact]
    public void Constructor_Should_RejectEmbeddedNullCharacter()
    {
        Assert.Throws<ArgumentException>(() => new MetadataTag("Bad\0Tag"));
    }

    [Fact]
    public void Deserialize_Should_RejectInvalidUtf8Bytes()
    {
        Span<byte> corrupted = stackalloc byte[MetadataTag.SizeInBytes];
        corrupted.Clear();
        corrupted[0] = 0xFF; // Invalid UTF-8 byte (also used as BlobSlotMarker sentinel)

        Assert.False(MetadataTag.TryDeserialize(corrupted, out _));
        byte[] corruptedBytes = corrupted.ToArray();
        Assert.Throws<System.Text.DecoderFallbackException>(() => MetadataTag.Deserialize(corruptedBytes));
    }

    [Fact]
    public void TrySerialize_Should_ReturnFalse_When_BufferTooSmall()
    {
        MetadataTag tag = new MetadataTag("Tag:Ok");
        Span<byte> shortBuffer = stackalloc byte[MetadataTag.SizeInBytes - 1];

        Assert.False(tag.TrySerialize(shortBuffer));
    }
}