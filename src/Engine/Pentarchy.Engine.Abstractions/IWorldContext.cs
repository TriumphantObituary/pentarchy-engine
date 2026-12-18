using System;

namespace Pentarchy.Engine.Abstractions;

public readonly record struct EdgeSnapshot(
    ulong SourceNodeId,
    ulong DestinationNodeId,
    double TraversalCost,
    uint Flags);

/// <summary>
/// Read-only world state surface exposed to Level 5 modules during Stages 1-4 and Slow Bus workers.
/// </summary>
public interface IWorldReadView
{
    bool TryGetAttribute(ulong entityId, string key, out double value);
    bool TryHasTag(ulong entityId, string tag);
    bool TryReadText(ulong entityId, int slotHint, out string text);
    int QueryEntitiesWithAttribute(string key, Span<ulong> destination);
    int QueryEntitiesWithTag(string tag, Span<ulong> destination);
    int GetOutgoingEdges(ulong sourceNodeId, Span<EdgeSnapshot> destination);
}

/// <summary>
/// Controlled write surface exposed to Level 5 modules during Stage 5 (Topological Transformer)
/// and Fast Bus systems, backed by quota enforcement and PageMutationJournal rollback.
/// </summary>
public interface IWorldWriteContext : IWorldReadView
{
    ulong SpawnEntity();
    void SetAttribute(ulong entityId, string key, double value);
    void SetText(ulong entityId, string text);
    void AddEdge(ulong sourceNodeId, ulong destinationNodeId, double traversalCost, uint flags = 0);
    bool TryEmitIntent(in IntentPacket followUpIntent);
}
