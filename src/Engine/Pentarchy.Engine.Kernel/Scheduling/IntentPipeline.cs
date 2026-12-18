using System;
using System.Collections.Generic;
using Pentarchy.Engine.Abstractions;
using Pentarchy.Engine.Core.Memory;
using Pentarchy.Engine.Kernel.Runtime;
using Pentarchy.Engine.Kernel.Sandbox;

namespace Pentarchy.Engine.Kernel.Scheduling;

public readonly record struct IntentDispatchResult(
    IntentPacket SettledPacket,
    bool WasVetoed,
    bool Faulted,
    string? FaultingModuleId,
    string? FaultMessage,
    int IntentsProcessed);

/// <summary>
/// 5-Stage Algebraic Intent Pipeline:
/// 1. IngressFilter (&& veto, read-only)
/// 2. SemanticInterpreter (| trait union, read-only)
/// 3. Accumulator (+ flat modifiers, read-only, deterministic ModuleId order)
/// 4. Scalar (* multipliers, read-only, deterministic ModuleId order)
/// 5. TopologicalTransformer (write gate, guarded by PageMutationJournal rollback)
/// </summary>
public sealed class IntentPipeline
{
    private readonly record struct ReadHandlerEntry(string ModuleId, IntentReadHandler Handler);
    private readonly record struct WriteHandlerEntry(string ModuleId, IntentWriteHandler Handler);

    private sealed class VerbHandlers
    {
        public readonly List<ReadHandlerEntry> Ingress = new();
        public readonly List<ReadHandlerEntry> Semantic = new();
        public readonly List<ReadHandlerEntry> Accumulator = new();
        public readonly List<ReadHandlerEntry> Scalar = new();
        public readonly List<WriteHandlerEntry> Transformer = new();
    }

    private sealed class ModuleRegistrarScope : IModuleRegistrar
    {
        private readonly IntentPipeline _pipeline;
        private readonly string _moduleId;

        public ModuleRegistrarScope(IntentPipeline pipeline, string moduleId)
        {
            _pipeline = pipeline;
            _moduleId = moduleId;
        }

        public void RegisterIngressFilter(VerbId verb, IntentReadHandler handler) =>
            _pipeline.AddReadHandler(verb, IntentStage.IngressFilter, _moduleId, handler);

        public void RegisterSemanticInterpreter(VerbId verb, IntentReadHandler handler) =>
            _pipeline.AddReadHandler(verb, IntentStage.SemanticInterpreter, _moduleId, handler);

        public void RegisterAccumulator(VerbId verb, IntentReadHandler handler) =>
            _pipeline.AddReadHandler(verb, IntentStage.Accumulator, _moduleId, handler);

        public void RegisterScalar(VerbId verb, IntentReadHandler handler) =>
            _pipeline.AddReadHandler(verb, IntentStage.Scalar, _moduleId, handler);

        public void RegisterTopologicalTransformer(VerbId verb, IntentWriteHandler handler) =>
            _pipeline.AddWriteHandler(verb, _moduleId, handler);
    }

    private readonly Dictionary<VerbId, VerbHandlers> _verbs = new();
    private readonly Queue<IntentPacket> _dispatchQueue = new(16);

    public IModuleRegistrar CreateRegistrar(string moduleId)
    {
        if (string.IsNullOrWhiteSpace(moduleId))
        {
            throw new ArgumentException("ModuleId cannot be null or whitespace.", nameof(moduleId));
        }

        return new ModuleRegistrarScope(this, moduleId);
    }

    public void RegisterModule(IPentarchyModule module)
    {
        ArgumentNullException.ThrowIfNull(module);
        module.Register(CreateRegistrar(module.Manifest.ModuleId));
    }

    /// <summary>
    /// Purges all stage handlers registered by a module so its AssemblyLoadContext can unload without pinning.
    /// </summary>
    public void UnregisterModule(string moduleId)
    {
        if (string.IsNullOrEmpty(moduleId))
        {
            return;
        }

        foreach (VerbHandlers handlers in _verbs.Values)
        {
            handlers.Ingress.RemoveAll(e => string.Equals(e.ModuleId, moduleId, StringComparison.Ordinal));
            handlers.Semantic.RemoveAll(e => string.Equals(e.ModuleId, moduleId, StringComparison.Ordinal));
            handlers.Accumulator.RemoveAll(e => string.Equals(e.ModuleId, moduleId, StringComparison.Ordinal));
            handlers.Scalar.RemoveAll(e => string.Equals(e.ModuleId, moduleId, StringComparison.Ordinal));
            handlers.Transformer.RemoveAll(e => string.Equals(e.ModuleId, moduleId, StringComparison.Ordinal));
        }
    }

    public IntentDispatchResult Dispatch(
        in IntentPacket initialPacket,
        KernelWorldContext world,
        DoubleBufferedWorldState doubleBuffer,
        PageMutationJournal journal,
        ModuleQuotaTracker? quotaTracker = null)
    {
        ArgumentNullException.ThrowIfNull(world);
        ArgumentNullException.ThrowIfNull(doubleBuffer);
        ArgumentNullException.ThrowIfNull(journal);

        _dispatchQueue.Clear();
        _dispatchQueue.Enqueue(initialPacket);

        IntentPacket lastSettled = initialPacket;
        bool lastVetoed = false;
        int processed = 0;

        world.AttachCascadeQueue(_dispatchQueue);
        try
        {
            while (_dispatchQueue.Count > 0)
            {
                IntentPacket packet = _dispatchQueue.Dequeue();
                processed++;

                if (!_verbs.TryGetValue(packet.Verb, out VerbHandlers? handlers))
                {
                    lastSettled = packet;
                    lastVetoed = packet.IsVetoed;
                    continue;
                }

                // Stages 1-4: Read-only algebraic funnel (no Level 3 mutations possible)
                if (!TryRunReadStage(handlers.Ingress, ref packet, world, stopOnVeto: true, out string? faultMod, out string? faultMsg) ||
                    packet.IsVetoed)
                {
                    if (faultMod != null)
                    {
                        return new IntentDispatchResult(packet, WasVetoed: true, Faulted: true, faultMod, faultMsg, processed);
                    }

                    lastSettled = packet;
                    lastVetoed = true;
                    continue;
                }

                if (!TryRunReadStage(handlers.Semantic, ref packet, world, stopOnVeto: false, out faultMod, out faultMsg) ||
                    !TryRunReadStage(handlers.Accumulator, ref packet, world, stopOnVeto: false, out faultMod, out faultMsg) ||
                    !TryRunReadStage(handlers.Scalar, ref packet, world, stopOnVeto: false, out faultMod, out faultMsg))
                {
                    return new IntentDispatchResult(packet, WasVetoed: true, Faulted: true, faultMod, faultMsg, processed);
                }

                // Stage 5: Single write gate guarded by PageMutationJournal (and optional ModuleQuotaTracker)
                for (int i = 0; i < handlers.Transformer.Count; i++)
                {
                    WriteHandlerEntry entry = handlers.Transformer[i];
                    try
                    {
                        IWorldWriteContext writeContext = quotaTracker != null
                            ? new QuotaEnforcedWorldContext(world, quotaTracker, entry.ModuleId)
                            : world;
                        entry.Handler(in packet, writeContext);
                    }
                    catch (Exception ex)
                    {
                        journal.Rollback(doubleBuffer.Live);
                        _dispatchQueue.Clear();
                        return new IntentDispatchResult(packet, WasVetoed: false, Faulted: true, entry.ModuleId, ex.Message, processed);
                    }
                }

                journal.Commit();
                lastSettled = packet;
                lastVetoed = false;
            }
        }
        finally
        {
            world.AttachCascadeQueue(null);
            _dispatchQueue.Clear();
        }

        return new IntentDispatchResult(lastSettled, lastVetoed, Faulted: false, null, null, processed);
    }

    private static bool TryRunReadStage(
        List<ReadHandlerEntry> entries,
        ref IntentPacket packet,
        IWorldReadView world,
        bool stopOnVeto,
        out string? faultingModuleId,
        out string? faultMessage)
    {
        for (int i = 0; i < entries.Count; i++)
        {
            ReadHandlerEntry entry = entries[i];
            try
            {
                entry.Handler(ref packet, world);
                if (stopOnVeto && packet.IsVetoed)
                {
                    faultingModuleId = null;
                    faultMessage = null;
                    return false;
                }
            }
            catch (Exception ex)
            {
                packet.IsVetoed = true;
                faultingModuleId = entry.ModuleId;
                faultMessage = ex.Message;
                return false;
            }
        }

        faultingModuleId = null;
        faultMessage = null;
        return true;
    }

    private void AddReadHandler(VerbId verb, IntentStage stage, string moduleId, IntentReadHandler handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        VerbHandlers handlers = GetOrCreateVerb(verb);

        List<ReadHandlerEntry> target = stage switch
        {
            IntentStage.IngressFilter => handlers.Ingress,
            IntentStage.SemanticInterpreter => handlers.Semantic,
            IntentStage.Accumulator => handlers.Accumulator,
            IntentStage.Scalar => handlers.Scalar,
            _ => throw new ArgumentOutOfRangeException(nameof(stage))
        };

        target.Add(new ReadHandlerEntry(moduleId, handler));
        target.Sort(static (a, b) => string.CompareOrdinal(a.ModuleId, b.ModuleId));
    }

    private void AddWriteHandler(VerbId verb, string moduleId, IntentWriteHandler handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        VerbHandlers handlers = GetOrCreateVerb(verb);
        handlers.Transformer.Add(new WriteHandlerEntry(moduleId, handler));
        handlers.Transformer.Sort(static (a, b) => string.CompareOrdinal(a.ModuleId, b.ModuleId));
    }

    private VerbHandlers GetOrCreateVerb(VerbId verb)
    {
        if (!_verbs.TryGetValue(verb, out VerbHandlers? handlers))
        {
            handlers = new VerbHandlers();
            _verbs[verb] = handlers;
        }

        return handlers;
    }
}
