using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Xunit;
using Pentarchy.Engine.Abstractions;
using Pentarchy.Engine.Core.Memory;
using Pentarchy.Engine.Core.Primitives;
using Pentarchy.Engine.Kernel.Routing;
using Pentarchy.Engine.Kernel.Runtime;
using Pentarchy.Engine.Kernel.Scheduling;

namespace Pentarchy.Engine.Kernel.Tests.Runtime;

public class SimulationKernelTests
{
    private static readonly VerbId HealVerb = new(10);

    [Fact]
    public async Task StepFrame_Should_OrchestrateSlowBusIntentsSyncAndQuarantineFaults()
    {
        using var kernel = new SimulationKernel(pageCount: 8, blobBlocksPerTier: 8, fastBusWorkers: 2);
        ulong hero = kernel.WorldContext.SpawnEntity();
        kernel.WorldContext.SetAttribute(hero, "HP", 50.0);
        kernel.IntentJournal.Commit();

        // Register a healthy intent module and a faulting intent module
        IModuleRegistrar healer = kernel.Intents.CreateRegistrar("Mod.Healer");
        healer.RegisterAccumulator(HealVerb, (ref IntentPacket p, IWorldReadView _) => p.FlatAccumulator += 10.0);
        healer.RegisterTopologicalTransformer(HealVerb, (in IntentPacket p, IWorldWriteContext w) =>
        {
            if (w.TryGetAttribute(p.TargetEntityId, "HP", out double hp))
            {
                w.SetAttribute(p.TargetEntityId, "HP", hp + p.SettledValue);
            }
        });

        IModuleRegistrar crasher = kernel.Intents.CreateRegistrar("Mod.Crasher");
        crasher.RegisterTopologicalTransformer(HealVerb, (in IntentPacket p, IWorldWriteContext w) =>
        {
            w.SetAttribute(p.TargetEntityId, "HP", -1.0);
            throw new InvalidOperationException("Crasher exploded!");
        });

        var trace = new List<string>();
        Span<IntentPacket> frame1Intents = stackalloc IntentPacket[1];
        frame1Intents[0] = IntentPacket.Create(HealVerb, hero, hero, baseValue: 5.0);

        // Frame 1: Mod.Crasher faults -> rolls back both Mod.Healer and Mod.Crasher writes for that intent, quarantines Mod.Crasher
        FrameExecutionReport report1 = kernel.StepFrame(frame1Intents, trace.Add);

        Assert.Equal(1UL, report1.FrameNumber);
        Assert.Equal(1, report1.IntentFaults);
        Assert.True(kernel.FaultPolicy.IsQuarantined("Mod.Crasher"));
        Assert.True(kernel.WorldContext.TryGetAttribute(hero, "HP", out double hpAfterFrame1));
        Assert.Equal(50.0, hpAfterFrame1);

        // Frame 2: Mod.Crasher is quarantined/unregistered -> Mod.Healer succeeds cleanly (+15.0)
        FrameExecutionReport report2 = kernel.StepFrame(frame1Intents, trace.Add);

        Assert.Equal(2UL, report2.FrameNumber);
        Assert.Equal(0, report2.IntentFaults);
        Assert.True(kernel.WorldContext.TryGetAttribute(hero, "HP", out double hpAfterFrame2));
        Assert.Equal(65.0, hpAfterFrame2);
        Assert.Equal(2UL, kernel.World.StandbyEpoch);

        // Slow Bus can now read the published StandbyEpoch = 2
        kernel.SlowBus.RegisterWorker("Mod.SlowObserver", (WorldStateRegistry standby, UnmanagedBlobArena? arena, DeferredCommandBuffer cmds) =>
        {
            if (kernel.Directory.GetActiveRegisters(hero, 0, stackalloc RoutingRegister[4]) > 0)
            {
                // Observe Standby cleanly
                _ = standby.Capacity;
            }
        });

        int slowFaults = await kernel.SlowBus.ExecuteBatchAsync(kernel.World);
        Assert.Equal(0, slowFaults);
    }
}
