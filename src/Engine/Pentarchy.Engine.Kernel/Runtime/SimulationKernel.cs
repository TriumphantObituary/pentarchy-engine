using System;
using System.Collections.Generic;
using Pentarchy.Engine.Abstractions;
using Pentarchy.Engine.Core.Memory;
using Pentarchy.Engine.Kernel.Routing;
using Pentarchy.Engine.Kernel.Sandbox;
using Pentarchy.Engine.Kernel.Scheduling;

namespace Pentarchy.Engine.Kernel.Runtime;

public readonly record struct FrameExecutionReport(
    ulong FrameNumber,
    int SlowBusApplied,
    int SlowBusRejected,
    int FastBusFaults,
    int IntentsProcessed,
    int IntentsVetoed,
    int IntentFaults,
    int BlobsReclaimed);

/// <summary>
/// Top-level Level 4 simulation orchestrator coordinating Slow Bus command drain,
/// Fast Bus partitioned execution, 5-Stage Intent Pipeline dispatch, fault containment,
/// and epoch-safe DoubleBufferedWorldState publication.
/// </summary>
public sealed class SimulationKernel : IDisposable
{
    private readonly List<IntentPacket> _slowIntentScratch = new(64);
    private bool _disposed;

    public UnmanagedBlobArena BlobArena { get; }
    public DoubleBufferedWorldState World { get; }
    public EntityStateDirectory Directory { get; }
    public PageMutationJournal IntentJournal { get; }
    public StateMarshaler Marshaler { get; }
    public KernelWorldContext WorldContext { get; }
    public IntentPipeline Intents { get; }
    public FastBusScheduler FastBus { get; }
    public SlowBusScheduler SlowBus { get; }
    public ModuleFaultPolicy FaultPolicy { get; }
    public ModuleQuotaTracker Quotas { get; }

    public ulong FrameNumber { get; private set; }

    public SimulationKernel(
        int pageCount = 64,
        int blobBlocksPerTier = 256,
        int fastBusWorkers = 0,
        int maxFaultsBeforeQuarantine = 1)
    {
        BlobArena = new UnmanagedBlobArena(UnmanagedBlobArena.DefaultMultiTierConfig(blobBlocksPerTier));
        World = new DoubleBufferedWorldState(pageCount, BlobArena, ownsBlobArena: false);
        Directory = new EntityStateDirectory(World.Live);
        IntentJournal = new PageMutationJournal(capacity: 256);
        Marshaler = new StateMarshaler(World, Directory, IntentJournal);
        WorldContext = new KernelWorldContext(World, Directory, Marshaler);
        Intents = new IntentPipeline();
        FastBus = new FastBusScheduler(fastBusWorkers);
        SlowBus = new SlowBusScheduler();
        FaultPolicy = new ModuleFaultPolicy(maxFaultsBeforeQuarantine);
        Quotas = new ModuleQuotaTracker();
    }

    public FrameExecutionReport StepFrame(
        ReadOnlySpan<IntentPacket> intents = default,
        Action<string>? traceLog = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        FrameNumber++;

        // 1. Drain deferred Slow Bus commands into Live
        SlowBus.DrainAll(World.Live, out int slowApplied, out int slowRejected);

        // 2. Execute Fast Bus systems across disjoint RegistryPartitionViews
        int fastFaults = FastBus.ExecuteFrame(World.Live, FaultPolicy, traceLog);

        // 3. Dispatch 5-Stage Algebraic Intent Packets (Slow Bus proposed + caller-supplied)
        int intentsProcessed = 0;
        int intentsVetoed = 0;
        int intentFaults = 0;

        _slowIntentScratch.Clear();
        SlowBus.DrainProposedIntents(_slowIntentScratch);
        for (int i = 0; i < _slowIntentScratch.Count; i++)
        {
            IntentPacket slowPacket = _slowIntentScratch[i];
            DispatchSingleIntent(in slowPacket, traceLog, ref intentsProcessed, ref intentsVetoed, ref intentFaults);
        }
        _slowIntentScratch.Clear();

        for (int i = 0; i < intents.Length; i++)
        {
            DispatchSingleIntent(in intents[i], traceLog, ref intentsProcessed, ref intentsVetoed, ref intentFaults);
        }

        // 4. Publish Live -> Standby and reclaim retired blobs from the synced epoch
        int blobsReclaimed = World.SyncStandby();

        return new FrameExecutionReport(
            FrameNumber: FrameNumber,
            SlowBusApplied: slowApplied,
            SlowBusRejected: slowRejected,
            FastBusFaults: fastFaults,
            IntentsProcessed: intentsProcessed,
            IntentsVetoed: intentsVetoed,
            IntentFaults: intentFaults,
            BlobsReclaimed: blobsReclaimed);
    }

    private void DispatchSingleIntent(
        in IntentPacket packet,
        Action<string>? traceLog,
        ref int intentsProcessed,
        ref int intentsVetoed,
        ref int intentFaults)
    {
        IntentDispatchResult result = Intents.Dispatch(in packet, WorldContext, World, IntentJournal, Quotas);
        intentsProcessed += result.IntentsProcessed;

        if (result.WasVetoed)
        {
            intentsVetoed++;
        }

        if (result.Faulted && result.FaultingModuleId != null)
        {
            intentFaults++;
            FaultPolicy.RecordFault(result.FaultingModuleId, result.FaultMessage ?? "Unknown fault");
            Intents.UnregisterModule(result.FaultingModuleId);
            traceLog?.Invoke(
                $"[Frame={FrameNumber} Epoch={World.LiveEpoch}] Verb={packet.Verb.Value} FAULT Module={result.FaultingModuleId} Error={result.FaultMessage} -> ROLLED_BACK");
        }
        else
        {
            traceLog?.Invoke(
                $"[Frame={FrameNumber} Epoch={World.LiveEpoch}] Verb={packet.Verb.Value} Src={packet.SourceEntityId} Dst={packet.TargetEntityId} Vetoed={result.WasVetoed} Traits=0x{result.SettledPacket.TraitMask:X} Settled={result.SettledPacket.SettledValue}");
        }
    }

    public void UnregisterModule(string moduleId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        Intents.UnregisterModule(moduleId);
        FastBus.UnregisterModule(moduleId);
        SlowBus.UnregisterModule(moduleId);
        FaultPolicy.ClearModule(moduleId);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        SlowBus.Dispose();
        FastBus.Dispose();
        IntentJournal.Dispose();
        World.Dispose();
        BlobArena.Dispose();
    }
}
