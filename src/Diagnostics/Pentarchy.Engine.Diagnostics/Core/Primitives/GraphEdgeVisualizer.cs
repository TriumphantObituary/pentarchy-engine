using System;
using System.Buffers.Binary;
using System.Text;
using Pentarchy.Engine.Core.Primitives;

namespace Pentarchy.Engine.Diagnostics.Primitives;

/// <summary>
/// Audits relational GraphEdges, unraveling source/destination metrics, bitfield flags, and slot alignment.
/// </summary>
public static class GraphEdgeVisualizer
{
    public static string Render(GraphEdge edge)
    {
        Span<byte> scratch = stackalloc byte[GraphEdge.SizeInBytes];
        edge.Serialize(scratch);

        uint tailPadding = BinaryPrimitives.ReadUInt32LittleEndian(scratch.Slice(28, 4));

        StringBuilder sb = new();
        sb.AppendLine($"[GraphEdge] Node({edge.SourceNodeId}) ──[{edge.TraversalCost:F3}]──> Node({edge.DestinationNodeId})");
        sb.AppendLine($"  ├─ Active Flags Bitfield : {Convert.ToString(edge.Flags, 2).PadLeft(32, '0')} (Raw: 0x{edge.Flags:X8})");
        sb.AppendLine($"  └─ Tail Padding (28..31) : 0x{tailPadding:X8} {(tailPadding == 0 ? "[CLEAN]" : "[NON-ZERO]")}");
        return sb.ToString();
    }
}