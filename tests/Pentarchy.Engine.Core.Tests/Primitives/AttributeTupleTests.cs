using System;
using Xunit;
using Pentarchy.Engine.Core.Primitives;

namespace Pentarchy.Engine.Core.Tests.Primitives;

/// <summary>
/// Execution validation suite for the AttributeTuple primitive.
/// Enforces structural constraint invariants, boundary sizes, extreme float values,
/// and unboxed serialization stability.
/// </summary>
public class AttributeTupleTests
{
    [Fact]
    public void Constructor_Should_CorrectlyAssignProperties()
    {
        string expectedKey = "Health_Pool";
        double expectedValue = 100.0;

        AttributeTuple tuple = new AttributeTuple(expectedKey, expectedValue);

        Assert.Equal(expectedKey, tuple.Key);
        Assert.Equal(expectedValue, tuple.Value);
    }

    [Fact]
    public void Constructor_Should_ThrowArgumentNullException_When_KeyIsNull()
    {
        Assert.Throws<ArgumentNullException>(() => new AttributeTuple(null!, 5.0));
    }

    [Fact]
    public void Constructor_Should_ThrowArgumentException_When_KeyExceedsByteCeiling()
    {
        string illegalLongKey = "InvalidLengthKeyString25C"; // 25 ASCII bytes > 24B limit
        double dummyValue = 5.0;

        Assert.Throws<ArgumentException>(() => new AttributeTuple(illegalLongKey, dummyValue));
    }

    [Fact]
    public void Constructor_Should_AccountForMultiByteUtf8Symbols()
    {
        // Each '🔥' is 4 UTF-8 bytes: 6 * 4 = 24B (valid), 7 * 4 = 28B (invalid)
        string validMultiByteKey = "🔥🔥🔥🔥🔥🔥";
        string invalidMultiByteKey = "🔥🔥🔥🔥🔥🔥🔥";

        var validTuple = new AttributeTuple(validMultiByteKey, 10.0);
        Assert.Equal(validMultiByteKey, validTuple.Key);

        Assert.Throws<ArgumentException>(() => new AttributeTuple(invalidMultiByteKey, 10.0));
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    [InlineData(-0.0)]
    [InlineData(double.MaxValue)]
    [InlineData(double.MinValue)]
    public void Serialization_RoundTrip_Should_PreserveBoundaryAndSpecialDoubleValues(double extremeValue)
    {
        // L2-EC-028: Verify special IEEE 754 bit patterns and max-length 24B key survive serialization
        AttributeTuple original = new AttributeTuple("Max24ByteKeyName_1234567", extremeValue);
        Span<byte> buffer = stackalloc byte[AttributeTuple.SizeInBytes];

        original.Serialize(buffer);
        AttributeTuple rehydrated = AttributeTuple.Deserialize(buffer);

        Assert.Equal(original.Key, rehydrated.Key);
        Assert.Equal(
            BitConverter.DoubleToUInt64Bits(original.Value),
            BitConverter.DoubleToUInt64Bits(rehydrated.Value));
    }

    [Fact]
    public void Serialization_RoundTrip_Should_PreservePerfectBitPrecision()
    {
        AttributeTuple original = new AttributeTuple("Speed_Modifier", -45.6789);
        Span<byte> preAllocatedBuffer = stackalloc byte[AttributeTuple.SizeInBytes];

        original.Serialize(preAllocatedBuffer);
        AttributeTuple rehydrated = AttributeTuple.Deserialize(preAllocatedBuffer);

        Assert.Equal(original.Key, rehydrated.Key);
        Assert.Equal(original.Value, rehydrated.Value);
        Assert.Equal(original, rehydrated);
    }

    [Fact]
    public void EqualityOverloads_Should_VerifyByValueBypassingBoxMechanics()
    {
        AttributeTuple instanceA = new AttributeTuple("Atk_Power", 55.0);
        AttributeTuple instanceB = new AttributeTuple("Atk_Power", 55.0);
        AttributeTuple instanceC = new AttributeTuple("Def_Power", 55.0);

        Assert.True(instanceA == instanceB);
        Assert.False(instanceA == instanceC);
        Assert.True(instanceA != instanceC);
        Assert.True(instanceA.Equals(instanceB));
        Assert.False(instanceA.Equals(instanceC));
        Assert.Equal(instanceA.GetHashCode(), instanceB.GetHashCode());
    }

    [Fact]
    public void Deserialization_Should_ThrowArgumentException_When_BufferLengthIsIncorrect()
    {
        byte[] invalidBuffer = new byte[31];

        Assert.Throws<ArgumentException>(() => AttributeTuple.Deserialize(invalidBuffer));
    }

    [Fact]
    public void DefaultStruct_Should_SerializeAndDeserializeSafely()
    {
        AttributeTuple defaultTuple = default;
        Span<byte> buffer = stackalloc byte[AttributeTuple.SizeInBytes];

        Assert.Equal(string.Empty, defaultTuple.Key);
        Assert.True(defaultTuple.TrySerialize(buffer));
        Assert.True(AttributeTuple.TryDeserialize(buffer, out AttributeTuple rehydrated));
        Assert.Equal(defaultTuple, rehydrated);
    }

    [Fact]
    public void Constructor_Should_RejectEmbeddedNullCharacter()
    {
        Assert.Throws<ArgumentException>(() => new AttributeTuple("Bad\0Key", 1.0));
    }

    [Fact]
    public void Deserialize_Should_RejectInvalidUtf8Bytes()
    {
        Span<byte> corrupted = stackalloc byte[AttributeTuple.SizeInBytes];
        corrupted.Clear();
        corrupted[0] = 0xFF; // Invalid UTF-8 byte

        Assert.False(AttributeTuple.TryDeserialize(corrupted, out _));
        byte[] corruptedBytes = corrupted.ToArray();
        Assert.Throws<System.Text.DecoderFallbackException>(() => AttributeTuple.Deserialize(corruptedBytes));
    }

    [Fact]
    public void TrySerialize_Should_ReturnFalse_When_BufferTooSmall()
    {
        AttributeTuple tuple = new AttributeTuple("HP", 42.0);
        Span<byte> shortBuffer = stackalloc byte[AttributeTuple.SizeInBytes - 1];

        Assert.False(tuple.TrySerialize(shortBuffer));
    }
}