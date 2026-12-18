using System;
using System.Collections.Generic;
using Pentarchy.Engine.Abstractions;

namespace Pentarchy.Engine.Kernel.Sandbox;

/// <summary>
/// Tracks and enforces per-module entity and slot/blob write budgets
/// so a runaway Level 5 module cannot exhaust Level 3 memory slabs.
/// </summary>
public sealed class ModuleQuotaTracker
{
    private sealed class QuotaState
    {
        public int MaxEntities;
        public int MaxSlots;
        public ModuleCapabilities Capabilities;
        public int EntitiesUsed;
        public int SlotsUsed;
    }

    private readonly Dictionary<string, QuotaState> _quotas = new(StringComparer.Ordinal);
    private readonly object _sync = new();

    public void RegisterModule(ModuleManifest manifest)
    {
        lock (_sync)
        {
            _quotas[manifest.ModuleId] = new QuotaState
            {
                MaxEntities = manifest.MaxEntities,
                MaxSlots = manifest.MaxSlots,
                Capabilities = manifest.Capabilities
            };
        }
    }

    public void EnsureCapability(string moduleId, ModuleCapabilities required)
    {
        lock (_sync)
        {
            if (_quotas.TryGetValue(moduleId, out QuotaState? state) &&
                (state.Capabilities & required) != required)
            {
                throw new UnauthorizedAccessException(
                    $"Module '{moduleId}' lacks required capability '{required}'.");
            }
        }
    }

    public void ClearModule(string moduleId)
    {
        lock (_sync)
        {
            _quotas.Remove(moduleId);
        }
    }

    public void ConsumeEntity(string moduleId)
    {
        lock (_sync)
        {
            if (!_quotas.TryGetValue(moduleId, out QuotaState? state))
            {
                return;
            }

            if (state.EntitiesUsed >= state.MaxEntities)
            {
                throw new InvalidOperationException(
                    $"Module '{moduleId}' exceeded entity spawn quota ({state.MaxEntities}).");
            }

            state.EntitiesUsed++;
        }
    }

    public void ConsumeSlot(string moduleId)
    {
        lock (_sync)
        {
            if (!_quotas.TryGetValue(moduleId, out QuotaState? state))
            {
                return;
            }

            if (state.SlotsUsed >= state.MaxSlots)
            {
                throw new InvalidOperationException(
                    $"Module '{moduleId}' exceeded slot write quota ({state.MaxSlots}).");
            }

            state.SlotsUsed++;
        }
    }

    public bool TryGetUsage(string moduleId, out int entitiesUsed, out int slotsUsed)
    {
        lock (_sync)
        {
            if (_quotas.TryGetValue(moduleId, out QuotaState? state))
            {
                entitiesUsed = state.EntitiesUsed;
                slotsUsed = state.SlotsUsed;
                return true;
            }

            entitiesUsed = 0;
            slotsUsed = 0;
            return false;
        }
    }
}

/// <summary>
/// Wraps an IWorldWriteContext for a specific Level 5 module to enforce ModuleQuotaTracker budgets.
/// </summary>
public sealed class QuotaEnforcedWorldContext : IWorldWriteContext
{
    private readonly IWorldWriteContext _inner;
    private readonly ModuleQuotaTracker _tracker;
    private readonly string _moduleId;

    public QuotaEnforcedWorldContext(IWorldWriteContext inner, ModuleQuotaTracker tracker, string moduleId)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _tracker = tracker ?? throw new ArgumentNullException(nameof(tracker));
        _moduleId = moduleId ?? throw new ArgumentNullException(nameof(moduleId));
    }

    public bool TryGetAttribute(ulong entityId, string key, out double value) =>
        _inner.TryGetAttribute(entityId, key, out value);

    public bool TryHasTag(ulong entityId, string tag) =>
        _inner.TryHasTag(entityId, tag);

    public bool TryReadText(ulong entityId, int slotHint, out string text) =>
        _inner.TryReadText(entityId, slotHint, out text);

    public int QueryEntitiesWithAttribute(string key, Span<ulong> destination) =>
        _inner.QueryEntitiesWithAttribute(key, destination);

    public int QueryEntitiesWithTag(string tag, Span<ulong> destination) =>
        _inner.QueryEntitiesWithTag(tag, destination);

    public int GetOutgoingEdges(ulong sourceNodeId, Span<EdgeSnapshot> destination) =>
        _inner.GetOutgoingEdges(sourceNodeId, destination);

    public ulong SpawnEntity()
    {
        _tracker.EnsureCapability(_moduleId, ModuleCapabilities.SpawnEntities);
        _tracker.ConsumeEntity(_moduleId);
        return _inner.SpawnEntity();
    }

    public void SetAttribute(ulong entityId, string key, double value)
    {
        _tracker.EnsureCapability(_moduleId, ModuleCapabilities.WriteState);
        _tracker.ConsumeSlot(_moduleId);
        _inner.SetAttribute(entityId, key, value);
    }

    public void SetText(ulong entityId, string text)
    {
        _tracker.EnsureCapability(_moduleId, ModuleCapabilities.WriteState);
        _tracker.ConsumeSlot(_moduleId);
        _inner.SetText(entityId, text);
    }

    public void AddEdge(ulong sourceNodeId, ulong destinationNodeId, double traversalCost, uint flags = 0)
    {
        _tracker.EnsureCapability(_moduleId, ModuleCapabilities.WriteState);
        _tracker.ConsumeSlot(_moduleId);
        _inner.AddEdge(sourceNodeId, destinationNodeId, traversalCost, flags);
    }

    public bool TryEmitIntent(in IntentPacket followUpIntent)
    {
        _tracker.EnsureCapability(_moduleId, ModuleCapabilities.EmitIntents);
        return _inner.TryEmitIntent(in followUpIntent);
    }
}
