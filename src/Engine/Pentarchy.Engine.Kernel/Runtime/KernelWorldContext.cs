using System;
using System.Collections.Generic;
using Pentarchy.Engine.Abstractions;
using Pentarchy.Engine.Core.Memory;
using Pentarchy.Engine.Core.Primitives;
using Pentarchy.Engine.Kernel.Routing;

namespace Pentarchy.Engine.Kernel.Runtime;

/// <summary>
/// Bridges Level 5 Abstractions (IWorldReadView / IWorldWriteContext) to Level 3 memory
/// via EntityStateDirectory, StateMarshaler, and PageMutationJournal.
/// </summary>
public sealed class KernelWorldContext : IWorldWriteContext
{
    public const int MaxCascadeDepth = 8;

    private readonly WorldStateRegistry _registry;
    private readonly EntityStateDirectory _directory;
    private readonly StateMarshaler _marshaler;
    private ulong _nextEntityId;
    private Queue<IntentPacket>? _cascadeQueue;

    public KernelWorldContext(
        DoubleBufferedWorldState world,
        EntityStateDirectory directory,
        StateMarshaler marshaler,
        ulong startingEntityId = 1)
    {
        ArgumentNullException.ThrowIfNull(world);
        _registry = world.Live;
        _directory = directory ?? throw new ArgumentNullException(nameof(directory));
        _marshaler = marshaler ?? throw new ArgumentNullException(nameof(marshaler));
        _nextEntityId = startingEntityId == 0 ? 1 : startingEntityId;
    }

    internal void AttachCascadeQueue(Queue<IntentPacket>? queue) => _cascadeQueue = queue;

    public bool TryGetAttribute(ulong entityId, string key, out double value)
    {
        value = 0.0;
        if (entityId == 0 || string.IsNullOrEmpty(key))
        {
            return false;
        }

        Span<RoutingRegister> registers = stackalloc RoutingRegister[64];
        int count = _directory.GetActiveRegisters(entityId, pageTypeMode: 0, registers);

        for (int i = 0; i < count; i++)
        {
            RoutingRegister reg = registers[i];
            if (_registry.TryFetchAttribute(reg.PageId, reg.SlotIndex, out AttributeTuple attr) &&
                string.Equals(attr.Key, key, StringComparison.Ordinal))
            {
                value = attr.Value;
                return true;
            }
        }

        return false;
    }

    public bool TryHasTag(ulong entityId, string tag)
    {
        if (entityId == 0 || tag == null)
        {
            return false;
        }

        Span<RoutingRegister> registers = stackalloc RoutingRegister[64];
        int count = _directory.GetActiveRegisters(entityId, pageTypeMode: 1, registers);

        for (int i = 0; i < count; i++)
        {
            if (_marshaler.TryReadText(registers[i], out string text) &&
                string.Equals(text, tag, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    public bool TryReadText(ulong entityId, int slotHint, out string text)
    {
        text = string.Empty;
        if (entityId == 0 || slotHint < 0)
        {
            return false;
        }

        Span<RoutingRegister> registers = stackalloc RoutingRegister[64];
        int count = _directory.GetActiveRegisters(entityId, pageTypeMode: 1, registers);
        if (slotHint >= count)
        {
            return false;
        }

        return _marshaler.TryReadText(registers[slotHint], out text);
    }

    public int QueryEntitiesWithAttribute(string key, Span<ulong> destination)
    {
        if (destination.IsEmpty || string.IsNullOrEmpty(key))
        {
            return 0;
        }

        int entityCount = _directory.TrackedEntityCount;
        if (entityCount == 0)
        {
            return 0;
        }

        ulong[]? rented = entityCount <= 256 ? null : new ulong[entityCount];
        Span<ulong> entities = entityCount <= 256 ? stackalloc ulong[entityCount] : rented.AsSpan(0, entityCount);
        int actualCount = _directory.GetTrackedEntityIds(entities);

        int written = 0;
        for (int i = 0; i < actualCount && written < destination.Length; i++)
        {
            if (TryGetAttribute(entities[i], key, out _))
            {
                destination[written++] = entities[i];
            }
        }

        return written;
    }

    public int QueryEntitiesWithTag(string tag, Span<ulong> destination)
    {
        if (destination.IsEmpty || tag == null)
        {
            return 0;
        }

        int entityCount = _directory.TrackedEntityCount;
        if (entityCount == 0)
        {
            return 0;
        }

        ulong[]? rented = entityCount <= 256 ? null : new ulong[entityCount];
        Span<ulong> entities = entityCount <= 256 ? stackalloc ulong[entityCount] : rented.AsSpan(0, entityCount);
        int actualCount = _directory.GetTrackedEntityIds(entities);

        int written = 0;
        for (int i = 0; i < actualCount && written < destination.Length; i++)
        {
            if (TryHasTag(entities[i], tag))
            {
                destination[written++] = entities[i];
            }
        }

        return written;
    }

    public int GetOutgoingEdges(ulong sourceNodeId, Span<EdgeSnapshot> destination)
    {
        if (sourceNodeId == 0 || destination.IsEmpty)
        {
            return 0;
        }

        Span<RoutingRegister> registers = stackalloc RoutingRegister[64];
        int count = _directory.GetActiveRegisters(sourceNodeId, pageTypeMode: 2, registers);

        int written = 0;
        for (int i = 0; i < count && written < destination.Length; i++)
        {
            RoutingRegister reg = registers[i];
            if (_registry.TryFetchEdge(reg.PageId, reg.SlotIndex, out GraphEdge edge))
            {
                destination[written++] = new EdgeSnapshot(
                    edge.SourceNodeId,
                    edge.DestinationNodeId,
                    edge.TraversalCost,
                    edge.Flags);
            }
        }

        return written;
    }

    public ulong SpawnEntity() => _nextEntityId++;

    public void SetAttribute(ulong entityId, string key, double value)
    {
        Span<RoutingRegister> registers = stackalloc RoutingRegister[64];
        int count = _directory.GetActiveRegisters(entityId, pageTypeMode: 0, registers);

        for (int i = 0; i < count; i++)
        {
            RoutingRegister reg = registers[i];
            if (_registry.TryFetchAttribute(reg.PageId, reg.SlotIndex, out AttributeTuple existing) &&
                string.Equals(existing.Key, key, StringComparison.Ordinal))
            {
                _marshaler.UpdateAttribute(reg, key, value);
                return;
            }
        }

        _ = _marshaler.WriteAttribute(entityId, key, value);
    }

    public void SetText(ulong entityId, string text)
    {
        _ = _marshaler.WriteText(entityId, text);
    }

    public void AddEdge(ulong sourceNodeId, ulong destinationNodeId, double traversalCost, uint flags = 0)
    {
        _ = _marshaler.WriteEdge(sourceNodeId, new GraphEdge(sourceNodeId, destinationNodeId, traversalCost, flags));
    }

    public bool TryEmitIntent(in IntentPacket followUpIntent)
    {
        if (_cascadeQueue == null || followUpIntent.CascadeDepth > MaxCascadeDepth)
        {
            return false;
        }

        _cascadeQueue.Enqueue(followUpIntent);
        return true;
    }
}
