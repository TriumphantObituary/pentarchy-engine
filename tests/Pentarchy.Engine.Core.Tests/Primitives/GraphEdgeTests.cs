using System;
using Xunit;
using Pentarchy.Engine.Core.Primitives;

namespace Pentarchy.Engine.Core.Tests.Primitives;

/// <summary>
/// Execution validation suite for the GraphEdge relational primitive.
/// Enforces layout-boundary compliance, zero-allocation serialization, boundary values,
/// and flag-bitfield purity.
/// </summary>
public class GraphEdgeTests
{
    [Fact]
    public void Constructor_Should_CorrectlyAssignProperties()
    {
        ulong expectedSource = 500;
        ulong expectedDest = 600;
        double expectedCost = 12.34;
        uint expectedFlags = 7;

        GraphEdge edge = new GraphEdge(expectedSource, expectedDest, expectedCost, expectedFlags);

        Assert.Equal(expectedSource, edge.SourceNodeId);
        Assert.Equal(expectedDest, edge.DestinationNodeId);
        Assert.Equal(expectedCost, edge.TraversalCost);
        Assert.Equal(expectedFlags, edge.Flags);
    }

    [Fact]
    public void Serialization_RoundTrip_Should_MaintainPerfectPrecisionBypassingHeap()
    {
        ulong expectedSource = 1001;
        ulong expectedDest = 2002;
        double expectedCost = 54.321;
        uint expectedFlags = 0b0000_0000_0000_0000_0000_0000_0000_0011; // 3 (Locked | Traversed)

        GraphEdge originalEdge = new GraphEdge(expectedSource, expectedDest, expectedCost, expectedFlags);
        Span<byte> preAllocatedBuffer = stackalloc byte[GraphEdge.SizeInBytes];

        originalEdge.Serialize(preAllocatedBuffer);
        GraphEdge rehydratedEdge = GraphEdge.Deserialize(preAllocatedBuffer);

        Assert.Equal(expectedSource, rehydratedEdge.SourceNodeId);
        Assert.Equal(expectedDest, rehydratedEdge.DestinationNodeId);
        Assert.Equal(expectedCost, rehydratedEdge.TraversalCost);
        Assert.Equal(expectedFlags, rehydratedEdge.Flags);
        Assert.Equal(originalEdge, rehydratedEdge);
    }

    [Theory]
    [InlineData(0UL, ulong.MaxValue, -0.0, 0u)]
    [InlineData(ulong.MaxValue, 0UL, double.NaN, uint.MaxValue)]
    [InlineData(123456789UL, 987654321UL, double.PositiveInfinity, 0x80000000u)]
    [InlineData(1UL, 2UL, double.NegativeInfinity, 0x0000FFFFu)]
    public void Serialization_RoundTrip_Should_PreserveExtremeBoundaryValues(
        ulong source,
        ulong dest,
        double cost,
        uint flags)
    {
        // L2-EC-028: Verify extreme 64-bit node IDs, non-finite costs, and full 32-bit flag masks
        GraphEdge original = new GraphEdge(source, dest, cost, flags);
        Span<byte> buffer = stackalloc byte[GraphEdge.SizeInBytes];

        original.Serialize(buffer);
        GraphEdge rehydrated = GraphEdge.Deserialize(buffer);

        Assert.Equal(original.SourceNodeId, rehydrated.SourceNodeId);
        Assert.Equal(original.DestinationNodeId, rehydrated.DestinationNodeId);
        Assert.Equal(
            BitConverter.DoubleToUInt64Bits(original.TraversalCost),
            BitConverter.DoubleToUInt64Bits(rehydrated.TraversalCost));
        Assert.Equal(original.Flags, rehydrated.Flags);
    }

    [Fact]
    public void Serialize_Should_ThrowArgumentException_When_BufferIsTooSmall()
    {
        GraphEdge edge = new GraphEdge(1, 2, 1.0, 0);
        byte[] invalidSmallBuffer = new byte[31];

        Assert.Throws<ArgumentException>(() => edge.Serialize(invalidSmallBuffer));
    }

    [Fact]
    public void Deserialize_Should_ThrowArgumentException_When_BufferLengthIsIncorrect()
    {
        byte[] invalidBuffer = new byte[33];

        Assert.Throws<ArgumentException>(() => GraphEdge.Deserialize(invalidBuffer));
    }

    [Fact]
    public void Serialize_Should_CleanlySanitizeTrailingPadding()
    {
        GraphEdge edge = new GraphEdge(10, 20, 5.5, 42);
        Span<byte> buffer = stackalloc byte[GraphEdge.SizeInBytes];
        buffer.Slice(28, 4).Fill(0xFF);

        edge.Serialize(buffer);

        for (int i = 28; i < 32; i++)
        {
            Assert.Equal(0x00, buffer[i]);
        }
    }

    [Fact]
    public void BitmaskFlags_Should_CombineAndEvaluateCorrectly()
    {
        uint flagIsWaterPath = 1 << 0;  // 1
        uint flagIsDangerous = 1 << 1;  // 2
        uint flagRequiresKey = 1 << 2;  // 4

        uint activeFlags = flagIsWaterPath | flagRequiresKey;

        GraphEdge edge = new GraphEdge(1, 2, 10.0, activeFlags);

        Assert.True((edge.Flags & flagIsWaterPath) != 0, "Water path flag should be active.");
        Assert.True((edge.Flags & flagRequiresKey) != 0, "Requires key flag should be active.");
        Assert.False((edge.Flags & flagIsDangerous) != 0, "Dangerous path flag should remain inactive.");
    }

    [Fact]
    public void EqualityOverloads_Should_VerifyByValueWithoutBoxing()
    {
        GraphEdge edgeA = new GraphEdge(10, 20, 1.5, 0);
        GraphEdge edgeB = new GraphEdge(10, 20, 1.5, 0);
        GraphEdge edgeC = new GraphEdge(10, 99, 1.5, 0);

        Assert.True(edgeA == edgeB);
        Assert.False(edgeA == edgeC);
        Assert.True(edgeA != edgeC);
        Assert.True(edgeA.Equals(edgeB));
        Assert.False(edgeA.Equals(edgeC));
        Assert.Equal(edgeA.GetHashCode(), edgeB.GetHashCode());
    }

    [Fact]
    public void TrySerializeAndTryDeserialize_Should_RespectBufferSizes()
    {
        GraphEdge edge = new GraphEdge(10, 20, 3.5, 9);
        Span<byte> shortBuffer = stackalloc byte[GraphEdge.SizeInBytes - 1];
        Span<byte> validBuffer = stackalloc byte[GraphEdge.SizeInBytes];

        Assert.False(edge.TrySerialize(shortBuffer));
        Assert.False(GraphEdge.TryDeserialize(shortBuffer, out _));

        Assert.True(edge.TrySerialize(validBuffer));
        Assert.True(GraphEdge.TryDeserialize(validBuffer, out GraphEdge rehydrated));
        Assert.Equal(edge, rehydrated);
    }
}